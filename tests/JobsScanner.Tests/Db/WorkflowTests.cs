using JobsScanner.Db;
using JobsScanner.Sources;
using static JobsScanner.Tests.Db.PostingWriterTests;

namespace JobsScanner.Tests.Db;

// Scan -> verdicts -> report -> the user's edits, end to end against a real Postgres
public class WorkflowTests
{
    private static readonly Profile Ai = new() { Id = "ai", Title = "AI — easy", Sources = ["dou", "robota"], GlobalRules = "Context.", Rules = "Easy AI jobs only." };
    private static readonly Profile Browse = new() { Id = "browse", Title = "Browse — remote", Sources = ["robota"], Report = false };

    private sealed class FakeSource(string id) : IJobSource
    {
        public string Id => id;
        public List<Vacancy> Next { get; set; } = [];
        public Exception? Fail { get; set; }

        public Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http) =>
            Fail != null ? Task.FromException<List<Vacancy>>(Fail) : Task.FromResult(Next.ToList());
    }

    private static Vacancy V(string source, string url, string title, string company, string text = "Опис") =>
        new() { Source = source, Url = url, Title = title, Company = company, Text = text, Location = "Київ" };

    private static async Task Seed(TestDatabase t, string profile, DateTime at, params PostingInput[] postings)
    {
        var w = new PostingWriter(t.Db);
        await w.RecordAsync(profile, postings);
        foreach (var s in postings.Select(p => p.Source).Distinct()) await w.MarkFetchAsync(profile, s, at, null);
    }

    [DbFact]
    public async Task Scan_records_marks_and_logs_and_a_failed_source_does_not_wipe_its_list()
    {
        await using var t = await TestDatabase.CreateAsync();
        var dou = new FakeSource("dou") { Next = [V("dou", "https://dou/1", "AI Automation Engineer", "Acme")] };
        var robota = new FakeSource("robota") { Next = [V("robota", "https://robota/1", "Prompt engineer", "Beta")] };
        var sources = new Dictionary<string, IJobSource> { ["dou"] = dou, ["robota"] = robota };
        var output = new StringWriter();
        var pipeline = new ScanPipeline(t.Db, sources, new HttpClient(), Tagger.Load("missing.json"), output);

        var first = await pipeline.RunAsync([Ai], T0);
        Assert.Equal(2, first.Profiles.Single().NewVacancies);
        Assert.Equal((0, 2), first.Verdicts["ai"]);

        robota.Fail = new HttpRequestException("403 (Forbidden)");
        dou.Next = [V("dou", "https://dou/1", "AI Automation Engineer", "Acme"), V("dou", "https://dou/2", "n8n developer", "Gamma")];
        var second = await pipeline.RunAsync([Ai], T0.AddHours(4));

        Assert.Equal(1, second.Profiles.Single().NewVacancies);
        Assert.Contains("[robota] ПОМИЛКА: 403 (Forbidden)", output.ToString());
        var titles = (await new VacancyQueries(t.Db).ProfileVacanciesAsync("ai")).Select(v => v.Title).Order();
        Assert.Equal(["AI Automation Engineer", "n8n developer", "Prompt engineer"], titles);
        Assert.Equal("robota", await t.ScalarAsync<string>("select errors->0->>'source' from scan_runs where id = 2"));
    }

    [DbFact]
    public async Task Pending_import_and_title_cache()
    {
        await using var t = await TestDatabase.CreateAsync();
        await Seed(t, "ai", T0,
            P("dou", "https://dou/1", "Prompt Engineer", "Acme", description: new string('x', 900)),
            P("robota", "https://robota/1", "ML Engineer", "Beta"));
        await Seed(t, "browse", T0, P("robota", "https://robota/9", "SMM", "Gamma"));
        var service = new VerdictService(t.Db);
        var version = Ai.RulesVersion;

        var batch = await service.PendingAsync([Ai, Browse], limit: 200);

        Assert.Equal(2, batch.Total);
        Assert.Equal(["ai"], batch.Rules.Profiles.Keys);   // browse: UI-only, never judged
        var prompt = batch.Items.Single(i => i.Title == "Prompt Engineer");
        Assert.Equal(version, prompt.RulesVersion);
        Assert.Equal(VerdictService.SnippetLength + 1, prompt.Snippet.Length); // cut + "…"

        var r = await service.ImportAsync(new VerdictBatch
        {
            Model = "opus",
            Verdicts =
            [
                new() { VacancyId = prompt.VacancyId, Profile = "ai", Verdict = "keep", Priority = 1, Reason = "промпти", RulesVersion = version },
                new() { VacancyId = batch.Items.Single(i => i.Title == "ML Engineer").VacancyId, Profile = "ai", Verdict = "drop", RulesVersion = "old" },
                new() { VacancyId = 999, Profile = "ai", Verdict = "keep", RulesVersion = version },
                new() { VacancyId = prompt.VacancyId, Profile = "ai", Verdict = "maybe", RulesVersion = version }
            ]
        }, [Ai, Browse], T0);
        Assert.Equal((1, 1, 2), (r.Saved, r.Stale, r.Invalid));
        Assert.Equal(1, await service.CountUnjudgedAsync("ai", version));

        // The same title from another company in the next scan gets the verdict without the model
        await Seed(t, "ai", T0.AddHours(4),
            P("dou", "https://dou/1", "Prompt Engineer", "Acme", T0.AddHours(4), description: new string('x', 900)),
            P("robota", "https://robota/1", "ML Engineer", "Beta", T0.AddHours(4)),
            P("djinni", "https://djinni/5", "Prompt engineer", "Delta", T0.AddHours(4)));
        await new PostingWriter(t.Db).MarkFetchAsync("ai", "djinni", T0.AddHours(4), null);
        Assert.Equal(1, await service.ApplyTitleCacheAsync("ai", version, T0.AddHours(4)));
        Assert.Equal("title-cache", await t.ScalarAsync<string>(
            "select method from vacancy_verdicts vv join postings p on p.vacancy_id = vv.vacancy_id where p.url = 'https://djinni/5'"));
        Assert.Equal(1, await service.CountUnjudgedAsync("ai", version)); // ML Engineer still waits

        // Hidden vacancies are not sent to the model
        await new Curation(t.Db).SetStatusAsync(Accounts.OwnerId, await t.ScalarAsync<long>("select vacancy_id from postings where url = 'https://robota/1'"), "hidden", null, T0);
        Assert.Equal(0, await service.CountUnjudgedAsync("ai", version));
    }

    [DbFact]
    public async Task Report_shows_new_relevant_unjudged_changed_and_moves_its_cursor()
    {
        await using var t = await TestDatabase.CreateAsync();
        var queries = new VacancyQueries(t.Db);
        var report = new ReportWriter(queries);
        await Seed(t, "ai", T0, P("dou", "https://dou/old", "Old AI role", "Acme"));
        var version = Ai.RulesVersion;
        await t.ExecAsync($"""
            insert into vacancy_verdicts (vacancy_id, profile_id, verdict, method, rules_version, judged_at)
            select id, 'ai', 'keep', 'ai', '{version}', now() from vacancies
            """);
        await report.MarkAsync(T0.AddMinutes(10));

        var t1 = T0.AddHours(4);
        await Seed(t, "ai", t1,
            P("dou", "https://dou/old", "Old AI role", "Acme", t1, description: "edited"),
            P("dou", "https://dou/k", "n8n automation", "Beta", t1),
            P("robota", "https://robota/k", "n8n automation", "Beta", t1, location: "Львів"),
            P("dou", "https://dou/d", "ML Researcher", "Gamma", t1),
            P("dou", "https://dou/u", "AI operator", "Delta", t1),
            P("dou", "https://dou/h", "Hidden one", "Eta", t1));
        // dou/old was first written with description "desc", now "edited": a content change
        var ids = (await t.QueryAsync<(string Url, long Id)>("select url, vacancy_id from postings")).ToDictionary(x => x.Url, x => x.Id);
        await t.ExecAsync($"""
            insert into vacancy_verdicts (vacancy_id, profile_id, verdict, priority, reason, method, rules_version, judged_at) values
              ({ids["https://dou/k"]}, 'ai', 'keep', 1, 'автоматизація', 'ai', '{version}', now()),
              ({ids["https://dou/d"]}, 'ai', 'drop', null, 'ML', 'ai', '{version}', now())
            """);
        await new Curation(t.Db).SetStatusAsync(Accounts.OwnerId, ids["https://dou/h"], "hidden", null, t1);
        await t.ExecAsync("insert into scan_runs (started_at, finished_at, profiles) values (@t1, @t1, '{ai}')", new { t1 });

        var text = await report.BuildAsync([Ai, Browse], t1.AddMinutes(10), new ReportOptions(UiUrl: "https://ui"));

        Assert.Contains("━━━ AI — easy", text);
        Assert.Contains("Приховано зі звіту: відгукнувся 0, сховано 1", text);
        Assert.Contains("Нові (1):", text);
        Assert.Contains("• n8n automation", text);
        Assert.Contains("Київ; Львів", text);
        Assert.Contains("DOU: https://dou/k", text);
        Assert.Contains("robota.ua: https://robota/k", text);
        Assert.Contains("ШІ: автоматизація", text);
        Assert.Contains("Ще не оцінені ШІ (1):", text);
        Assert.Contains("• AI operator", text);
        Assert.Contains("Змінились (текст оголошення оновлено) (1):", text);
        Assert.Contains("Відфільтровано ШІ серед нових: ML Researcher", text);
        Assert.DoesNotContain("Hidden one", text);
        Assert.Contains("Тільки в UI: 0 вакансій", text);
        Assert.Contains("https://ui", text);

        await report.MarkAsync(t1.AddMinutes(10));
        var again = await report.BuildAsync([Ai], t1.AddMinutes(20), new ReportOptions());
        Assert.Contains("Нових немає", again);
        Assert.Contains("УВАГА: за цей період не було жодного скану.", again);
    }

    [DbFact]
    public async Task Merge_and_split()
    {
        await using var t = await TestDatabase.CreateAsync();
        await Seed(t, "ai", T0,
            P("dou", "https://dou/1", "AI Engineer", "Acme"),
            P("djinni", "https://djinni/1", "AI-інженер", ""),
            P("robota", "https://robota/1", "AI Engineer", "Acme"));
        var ids = (await t.QueryAsync<(string Url, long Id)>("select url, vacancy_id from postings")).ToDictionary(x => x.Url, x => x.Id);
        Assert.Equal(ids["https://dou/1"], ids["https://robota/1"]);
        Assert.NotEqual(ids["https://dou/1"], ids["https://djinni/1"]);
        var curation = new Curation(t.Db);
        await curation.SetStatusAsync(Accounts.OwnerId, ids["https://djinni/1"], "star", null, T0);

        await curation.MergeAsync(ids["https://djinni/1"], ids["https://dou/1"]);
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*) from vacancies"));
        Assert.Equal("star", await t.ScalarAsync<string>("select status from user_marks"));
        Assert.Equal("manual", await t.ScalarAsync<string>("select match_method from postings where url = 'https://djinni/1'"));

        var postingId = await t.ScalarAsync<long>("select id from postings where url = 'https://robota/1'");
        var newId = await curation.SplitAsync(postingId);
        Assert.Equal(2, await t.ScalarAsync<int>("select count(*) from vacancies"));
        Assert.Equal(newId, await t.ScalarAsync<long>("select vacancy_id from postings where url = 'https://robota/1'"));
        Assert.Null(await t.ScalarOrNullAsync<string>("select status from user_marks where vacancy_id = @newId", new { newId }));

        // The split listing stays on its own in later scans (same URL -> same posting)
        await Seed(t, "ai", T0.AddHours(4), P("robota", "https://robota/1", "AI Engineer", "Acme", T0.AddHours(4)));
        Assert.Equal(newId, await t.ScalarAsync<long>("select vacancy_id from postings where url = 'https://robota/1'"));

        await Assert.ThrowsAsync<ArgumentException>(() => curation.MergeAsync(newId, newId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => curation.MergeAsync(newId, 99999));
    }
}
