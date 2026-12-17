using JobsScanner.Db;
using JobsScanner.Sources;
using static JobsScanner.Tests.Db.PostingWriterTests;

namespace JobsScanner.Tests.Db;

public class AccountsTests
{
    private const string Password = "correct horse";

    private static async Task<long> NewUser(TestDatabase t, string login = "friend")
    {
        var accounts = new Accounts(t.Db);
        var token = await accounts.RegisterTokenAsync() ?? await accounts.SetRegisterLinkAsync(true);
        var (id, error) = await accounts.RegisterAsync(token, login, Password);
        Assert.Null(error);
        return id!.Value;
    }

    private static Profile Search() => new() { Sources = ["robota"], Robota = new RobotaOptions { Keywords = ["x"] } };

    [DbFact]
    public async Task Registration_needs_the_current_link()
    {
        await using var t = await TestDatabase.CreateAsync();
        var accounts = new Accounts(t.Db);
        Assert.Null((await accounts.RegisterAsync(null, "friend", Password)).Id);
        Assert.Null((await accounts.RegisterAsync("", "friend", Password)).Id);
        var old = await accounts.SetRegisterLinkAsync(true);
        var current = await accounts.SetRegisterLinkAsync(true);
        Assert.Null((await accounts.RegisterAsync(old, "friend", Password)).Id);
        Assert.Null((await accounts.RegisterAsync(current, "x", Password)).Id);
        Assert.Null((await accounts.RegisterAsync(current, "friend", "short")).Id);
        Assert.NotNull((await accounts.RegisterAsync(current, "Friend", Password)).Id);
        Assert.Null((await accounts.RegisterAsync(current, "fRIEND", Password)).Id); // taken, whatever the case
        Assert.Null((await accounts.RegisterAsync(current, "owner", Password)).Id);
        await accounts.SetRegisterLinkAsync(false);
        Assert.Null((await accounts.RegisterAsync(current, "other", Password)).Id);
    }

    [DbFact]
    public async Task Login_sessions_and_switching_a_person_off()
    {
        await using var t = await TestDatabase.CreateAsync();
        var accounts = new Accounts(t.Db);
        var id = await NewUser(t);
        var now = DateTime.UtcNow;

        Assert.Equal(id, await accounts.LoginAsync(" FRIEND ", Password));
        Assert.Null(await accounts.LoginAsync("friend", "wrong password"));
        Assert.Null(await accounts.LoginAsync("nobody", Password));
        Assert.Null(await accounts.LoginAsync("owner", "")); // the owner has no password yet
        Assert.DoesNotContain(Password, await t.ScalarAsync<string>("select password_hash from users where login = 'friend'"));

        var token = await accounts.StartSessionAsync(id, now);
        Assert.Equal("friend", (await accounts.BySessionAsync(token, now))!.Login);
        Assert.Null(await accounts.BySessionAsync(token + "x", now));
        Assert.Null(await accounts.BySessionAsync(token, now + Accounts.SessionLife + TimeSpan.FromMinutes(1)));
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from user_sessions where token_hash = @token", new { token }));

        Assert.True(await accounts.UpdateAsync(id, 2, false, 50, disabled: true));
        Assert.Null(await accounts.BySessionAsync(token, now));
        Assert.Null(await accounts.LoginAsync("friend", Password));
        Assert.False(await accounts.UpdateAsync(Accounts.OwnerId, 0, false, 0, disabled: true)); // never the owner
    }

    [DbFact]
    public async Task A_reset_link_works_once_and_signs_devices_out()
    {
        await using var t = await TestDatabase.CreateAsync();
        var accounts = new Accounts(t.Db);
        var id = await NewUser(t);
        var now = DateTime.UtcNow;
        var session = await accounts.StartSessionAsync(id, now);

        var first = await accounts.CreateResetLinkAsync(id, now);
        var second = await accounts.CreateResetLinkAsync(id, now);
        Assert.Null((await accounts.ResetAsync(first, "new password", now)).Id); // replaced
        Assert.Null((await accounts.ResetAsync(second, "short", now)).Id);       // not used up by a bad password
        Assert.Equal(id, (await accounts.ResetAsync(second, "new password", now)).Id);
        Assert.Null((await accounts.ResetAsync(second, "another one", now)).Id);
        Assert.Null(await accounts.BySessionAsync(session, now));
        Assert.Equal(id, await accounts.LoginAsync("friend", "new password"));

        var late = await accounts.CreateResetLinkAsync(id, now);
        Assert.Null((await accounts.ResetAsync(late, "new password", now.AddHours(25))).Id);
        Assert.Null(await accounts.CreateResetLinkAsync(Accounts.OwnerId, now));
    }

    [DbFact]
    public async Task Profile_limit_counts_switched_on_profiles()
    {
        await using var t = await TestDatabase.CreateAsync();
        var store = new ProfileStore(t.Db);
        var id = await NewUser(t);
        var a = await store.CreateAsync(id, "a", Search(), null, "");
        Assert.NotNull(a);
        Assert.NotNull(await store.CreateAsync(id, "b", Search(), null, ""));
        Assert.Null(await store.CreateAsync(id, "c", Search(), null, ""));
        Assert.True(await store.SetEnabledAsync(a!, id, false));
        Assert.NotNull(await store.CreateAsync(id, "c", Search(), null, ""));
        Assert.False(await store.SetEnabledAsync(a!, id, true));
        await new Accounts(t.Db).UpdateAsync(id, 3, false, 50, false);
        Assert.True(await store.SetEnabledAsync(a!, id, true));
        for (var i = 0; i < 5; i++) Assert.NotNull(await store.CreateAsync(Accounts.OwnerId, "o", Search(), null, "")); // no limit
    }

    [DbFact]
    public async Task Profiles_pause_after_five_days_away_and_a_visit_resumes_them()
    {
        await using var t = await TestDatabase.CreateAsync();
        var accounts = new Accounts(t.Db);
        var store = new ProfileStore(t.Db);
        var id = await NewUser(t);
        await store.CreateAsync(id, "friend's", Search(), null, "");
        await store.CreateAsync(Accounts.OwnerId, "owner's", Search(), null, "");
        Assert.Equal(2, (await store.ActiveAsync()).Count);

        await t.ExecAsync("update users set last_visit_at = now() - interval '6 days'");
        Assert.Equal(["owner's"], (await store.ActiveAsync()).Select(p => p.Title)); // the owner never pauses

        Assert.True(await accounts.VisitAsync(id, DateTime.UtcNow));
        Assert.Equal(2, (await store.ActiveAsync()).Count);
        Assert.False(await accounts.VisitAsync(id, DateTime.UtcNow));

        await t.ExecAsync("update users set last_visit_at = now() - interval '4 days'");
        Assert.Equal(2, (await store.ActiveAsync()).Count);
        Assert.False(await accounts.VisitAsync(id, DateTime.UtcNow));
    }

    [DbFact]
    public async Task Seeding_takes_the_files_over_once_and_keeps_rules_versions()
    {
        await using var t = await TestDatabase.CreateAsync();
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "profiles.json"), """
            { "profiles": [ { "id": "ai", "title": "AI", "sources": ["dou"], "dou": { "search": "AI" } },
                            { "id": "browse", "title": "B", "sources": ["robota"], "report": false, "tags": ["*"], "enabled": false } ] }
            """);
        File.WriteAllText(Path.Combine(dir, "filter-rules.md"), "## global\nMe.\n\n## ai\nEasy ones.\n");
        var store = new ProfileStore(t.Db);

        Assert.Equal(2, await store.SeedAsync(dir));
        Assert.Equal(0, await store.SeedAsync(dir));

        var ai = (await store.GetAsync("ai"))!.ToProfile();
        Assert.Equal("AI", ai.Dou!.Search);
        Assert.True(ai.Judged);
        Assert.Equal(FilterRules.Load(dir).VersionOf("ai"), ai.RulesVersion); // nothing is judged again after the move
        var browse = (await store.GetAsync("browse"))!.ToProfile();
        Assert.False(browse.Enabled);
        Assert.False(browse.Judged);
        Assert.Equal(["*"], browse.Tags!);
    }

    [DbFact]
    public async Task Marks_are_separate_and_follow_a_handed_over_profile()
    {
        await using var t = await TestDatabase.CreateAsync();
        var store = new ProfileStore(t.Db);
        var queries = new VacancyQueries(t.Db);
        var curation = new Curation(t.Db);
        var friend = await NewUser(t);
        var mine = (await store.CreateAsync(Accounts.OwnerId, "mine", Search(), null, ""))!;
        var theirs = (await store.CreateAsync(friend, "theirs", Search(), null, ""))!;
        var writer = new PostingWriter(t.Db);
        foreach (var p in new[] { mine, theirs })
        {
            await writer.RecordAsync(p, [P("robota", "https://robota/1", "SMM", "Acme")]);
            await writer.MarkFetchAsync(p, "robota", T0, null);
        }
        var v = await t.ScalarAsync<long>("select id from vacancies");

        await curation.SetStatusAsync(Accounts.OwnerId, v, "hidden", null, T0);
        Assert.Equal("hidden", (await queries.ProfileVacanciesAsync(mine)).Single().Status);
        Assert.Null((await queries.ProfileVacanciesAsync(theirs)).Single().Status);
        await curation.SetStatusAsync(friend, v, "star", null, T0);
        Assert.Equal("star", (await queries.ProfileVacanciesAsync(theirs)).Single().Status);
        Assert.Equal("hidden", (await queries.ProfileVacanciesAsync(mine)).Single().Status);
        var counts = (await queries.ProfileCountsAsync()).ToDictionary(c => c.ProfileId, c => c.Active);
        Assert.False(counts.ContainsKey(mine));
        Assert.Equal(1, counts[theirs]);

        var heir = await NewUser(t, "heir");
        Assert.True(await store.TransferAsync(mine, heir));
        Assert.Equal("hidden", (await queries.ProfileVacanciesAsync(mine)).Single().Status); // copied with the profile
        Assert.False(await store.TransferAsync(mine, 999));

        await store.DeleteAsync(theirs);
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*)::int from vacancies"));
        Assert.Empty(await queries.ProfileVacanciesAsync(theirs));
    }

    [DbFact]
    public async Task Profiles_with_different_settings_do_not_spoil_a_shared_listing()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("a", [P("djinni", "https://djinni/1", "Dev", "", location: "віддалено") with { Reservation = true }]);
        await writer.RecordAsync("b", [P("djinni", "https://djinni/1", "Dev", "", T0.AddHours(1), location: "") with { Reservation = null }]);
        await writer.RecordAsync("a", [P("djinni", "https://djinni/1", "Dev", "", T0.AddHours(2), location: "віддалено") with { Reservation = null }]);

        Assert.Equal(0, await t.ScalarAsync<int>("select count(*)::int from postings where content_changed is not null"));
        Assert.Equal("віддалено", await t.ScalarAsync<string>("select location from postings"));
        Assert.True(await t.ScalarAsync<bool>("select reservation from postings"));
    }

    private sealed class OneSource : IJobSource
    {
        public string Id => "robota";
        public Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http) =>
            Task.FromResult<List<Vacancy>>([new() { Source = "robota", Url = "https://robota/" + profile.Title, Title = profile.Title }]);
    }

    [DbFact]
    public async Task Queued_searches_run_once_and_one_person_waits_ten_minutes()
    {
        await using var t = await TestDatabase.CreateAsync();
        var store = new ProfileStore(t.Db);
        var queue = new ScanQueue(t.Db);
        var friend = await NewUser(t);
        var a = (await store.CreateAsync(friend, "a", Search(), null, ""))!;
        var b = (await store.CreateAsync(friend, "b", Search(), null, ""))!;
        var now = T0; // whole microseconds, as Postgres stores them

        Assert.Equal(now, await queue.EnqueueAsync(friend, [a], now));
        Assert.Equal(now.AddMinutes(10), await queue.EnqueueAsync(friend, [b], now));
        var own = (await store.CreateAsync(Accounts.OwnerId, "o", Search(), null, ""))!;
        Assert.Equal(now, await queue.EnqueueAsync(Accounts.OwnerId, [own], now)); // others don't wait for them

        await t.ExecAsync("update scan_requests set not_before = now() + interval '5 minutes' where profile_id = @b", new { b });
        var worker = new ScanWorker(t.Db, Path.GetTempPath(), new HttpClient(), new Dictionary<string, IJobSource> { ["robota"] = new OneSource() });
        Assert.True(await worker.RunNextAsync());
        Assert.True(await worker.RunNextAsync());
        Assert.False(await worker.RunNextAsync()); // b is not due yet
        var states = await queue.StatesAsync();
        Assert.NotNull(states[a].FinishedAt);
        Assert.Null(states[b].StartedAt);

        // Searching one profile leaves the other's "new since" alone
        var queries = new VacancyQueries(t.Db);
        Assert.Null(await queries.LastScanAsync(b));
        var before = await queries.LastScanAsync(a);
        await queue.EnqueueAsync(Accounts.OwnerId, [own], DateTime.UtcNow);
        Assert.True(await worker.RunNextAsync());
        Assert.Equal(before, await queries.LastScanAsync(a));
        Assert.Equal(1, (await queries.ProfileCountsAsync()).Single(c => c.ProfileId == a).New);
    }

    [DbFact]
    public async Task Ai_is_for_those_the_owner_allowed_with_a_daily_limit()
    {
        await using var t = await TestDatabase.CreateAsync();
        var accounts = new Accounts(t.Db);
        var store = new ProfileStore(t.Db);
        var service = new VerdictService(t.Db);
        var friend = await NewUser(t);
        await accounts.SetGlobalRulesAsync(friend, "I am a cook.");
        var own = (await store.CreateAsync(Accounts.OwnerId, "own", Search(), null, "rules"))!;
        var theirs = (await store.CreateAsync(friend, "theirs", Search(), null, "kitchen only"))!;
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync(own, [P("robota", "https://robota/0", "Job zero", "Acme")]);
        await writer.RecordAsync(theirs, [.. Enumerable.Range(1, 5).Select(i => P("robota", $"https://robota/{i}", $"Cook number {i}", $"C{i}", T0.AddHours(1)))]);
        foreach (var p in new[] { own, theirs }) await writer.MarkFetchAsync(p, "robota", T0, null);

        Assert.Equal(1, (await service.PendingAsync(await store.ActiveAsync(), 100)).Total); // AI is off for the friend

        await accounts.UpdateAsync(friend, 2, aiEnabled: true, aiDailyLimit: 3, disabled: false);
        var batch = await service.PendingAsync(await store.ActiveAsync(), 100);
        Assert.Equal(4, batch.Total);
        Assert.Equal(own, batch.Items[0].Profile); // the owner's first, though older
        Assert.Equal("I am a cook.", batch.Rules.Profiles[theirs].Global);
        Assert.Equal("", batch.Rules.Profiles[own].Global);

        var verdicts = batch.Items.Where(i => i.Profile == theirs).Take(2).Select(i => new VerdictInput
            { VacancyId = i.VacancyId, Profile = theirs, Verdict = "keep", Priority = 1, RulesVersion = i.RulesVersion }).ToList();
        Assert.Equal(2, (await service.ImportAsync(new VerdictBatch { Verdicts = verdicts }, await store.ActiveAsync(), DateTime.UtcNow)).Saved);
        Assert.Equal(2, (await service.PendingAsync(await store.ActiveAsync(), 100)).Total); // own + 1 left of today's 3

        await accounts.UpdateAsync(friend, 2, aiEnabled: false, aiDailyLimit: 3, disabled: false);
        Assert.Equal(2, (await service.ImportAsync(new VerdictBatch { Verdicts = verdicts }, await store.ActiveAsync(), DateTime.UtcNow)).Invalid);
    }

    [DbFact]
    public async Task Reports_go_to_the_owner_and_irrelevant_only_hides()
    {
        await using var t = await TestDatabase.CreateAsync();
        var reports = new VacancyReports(t.Db);
        var friend = await NewUser(t);
        var profile = (await new ProfileStore(t.Db).CreateAsync(friend, "p", Search(), null, ""))!;
        await new PostingWriter(t.Db).RecordAsync(profile, [P("robota", "https://robota/1", "SMM", "Acme"), P("robota", "https://robota/2", "Cook", "Beta")]);
        var ids = (await t.QueryAsync<(string Url, long Id)>("select url, vacancy_id from postings")).ToDictionary(x => x.Url, x => x.Id);
        long one = ids["https://robota/1"], two = ids["https://robota/2"];

        Assert.Null(await reports.AddAsync(friend, one, profile, "irrelevant", "", T0));
        Assert.Empty(await reports.OpenAsync());
        Assert.Equal("hidden", await t.ScalarAsync<string>("select status from user_marks where user_id = @friend", new { friend }));

        Assert.Null(await reports.AddAsync(friend, two, profile, "scam", "просять гроші", T0));
        Assert.Null(await reports.AddAsync(friend, two, profile, "scam", "ще раз", T0));
        var open = Assert.Single(await reports.OpenAsync());
        Assert.Equal(("friend", "Cook", "scam", "просять гроші"), (open.Login, open.Title, open.Reason, open.Note));

        Assert.NotNull(await reports.AddAsync(friend, two, profile, "whatever", "", T0));
        Assert.NotNull(await reports.AddAsync(friend, two, profile, "other", "", T0));
        Assert.NotNull(await reports.AddAsync(friend, 999, profile, "scam", "", T0));
        Assert.NotNull(await reports.AddAsync(friend, two, "nope", "scam", "", T0));

        await new Curation(t.Db).MergeAsync(two, one); // a complaint and marks survive a merge
        Assert.Equal(one, Assert.Single(await reports.OpenAsync()).VacancyId);
        Assert.True(await reports.ResolveAsync(open.Id, T0));
        Assert.Empty(await reports.OpenAsync());
    }

    [DbFact]
    public async Task Migration_moves_the_old_marks_to_the_owner()
    {
        await using var t = await TestDatabase.CreateAsync(migrate: false);
        await t.ExecAsync(VacancyDb.EmbeddedMigrations().Single(m => m.Name.StartsWith("001")).Sql);
        await t.ExecAsync("""
            insert into vacancies (title, title_norm, title_words, first_seen, last_seen, status, status_at, status_note)
            values ('A', 'a', 'a', now(), now(), 'applied', now(), 'n'), ('B', 'b', 'b', now(), now(), null, null, null)
            """);
        await t.ExecAsync(VacancyDb.EmbeddedMigrations().Single(m => m.Name.StartsWith("002")).Sql);

        var (user, status, note) = Assert.Single(await t.QueryAsync<(long, string, string)>("select user_id, status, note from user_marks"));
        Assert.Equal((Accounts.OwnerId, "applied", "n"), (user, status, note));
        Assert.Equal(2, await t.ScalarAsync<long>("insert into users (login, login_key) values ('x', 'x') returning id"));
    }
}
