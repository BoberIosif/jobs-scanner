using JobsScanner.Db;

namespace JobsScanner.Tests.Db;

public class PostingWriterTests
{
    internal static readonly DateTime T0 = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

    internal static PostingInput P(string source, string url, string title, string company,
        DateTime? at = null, string description = "desc", string salary = "", string location = "Київ",
        DateTimeOffset? published = null) =>
        new(source, url, title, company, location, salary,
            published ?? new DateTimeOffset((at ?? T0).AddHours(-12), TimeSpan.Zero).ToOffset(TimeSpan.FromHours(2)), // non-UTC on purpose
            Reservation: false, description, ["IT"], ["english"], at ?? T0, at ?? T0);

    private static async Task<long> VacancyOf(TestDatabase t, string url) =>
        await t.ScalarAsync<long>("select vacancy_id from postings where url = @url", new { url });

    [DbFact]
    public async Task Migrations_apply_once()
    {
        await using var t = await TestDatabase.CreateAsync(migrate: false);

        var first = await t.Db.MigrateAsync();
        var second = await t.Db.MigrateAsync();

        Assert.Equal(["001_init.sql", "002_users_profiles.sql"], first);
        Assert.Empty(second);
    }

    [DbFact]
    public async Task New_listing_creates_vacancy_and_profile_link()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);

        var r = await writer.RecordAsync("dotnet-all", [P("dou", "https://dou/1", "Senior .NET Developer", "ТОВ Acme", salary: "$4000–5000")]);

        Assert.Equal(new RecordResult(1, 1, 1, 0), r);
        Assert.Equal("acme", await t.ScalarAsync<string>("select company_key from vacancies"));
        Assert.Equal("senior dotnet developer", await t.ScalarAsync<string>("select title_words from vacancies"));
        Assert.Equal(4000m, await t.ScalarAsync<decimal>("select salary_min from postings"));
        Assert.Equal("new", await t.ScalarAsync<string>("select match_method from postings"));
        Assert.Equal("dotnet-all", await t.ScalarAsync<string>("select profile_id from posting_profiles"));
    }

    [DbFact]
    public async Task Same_url_updates_listing_and_flags_content_change()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme")]);

        var same = await writer.RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme", T0.AddHours(4))]);
        Assert.Equal(new RecordResult(1, 0, 0, 0), same);
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from postings where content_changed is not null"));

        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme", T0.AddHours(8), description: "new text")]);
        Assert.Equal(T0.AddHours(8), await t.ScalarAsync<DateTime>("select content_changed from postings"));
        Assert.Equal(T0.AddHours(8), await t.ScalarAsync<DateTime>("select last_seen from vacancies"));
        Assert.Equal(T0, await t.ScalarAsync<DateTime>("select first_seen from postings"));
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*) from vacancies"));
    }

    [DbFact]
    public async Task Matching_levels_exact_words_fuzzy()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Senior .NET Developer", "Acme")]);

        await writer.RecordAsync("p",
        [
            P("robota", "https://robota/1", "Senior .NET developer!", "ТОВ «ACME»", T0.AddDays(1)),   // exact
            P("work", "https://work/1", "Senior .NET Engineer (Remote)", "Acme LLC", T0.AddDays(1)),    // words
            P("robota", "https://robota/2", "Senior .NET Developers", "Acme", T0.AddDays(1)),           // fuzzy
            P("robota", "https://robota/3", "Senior .NET Developer", "Other", T0.AddDays(1)),           // other company
            P("robota", "https://robota/4", "Middle QA", "Acme", T0.AddDays(1))                         // other title
        ]);

        var dou = await VacancyOf(t, "https://dou/1");
        Assert.Equal(dou, await VacancyOf(t, "https://robota/1"));
        Assert.Equal(dou, await VacancyOf(t, "https://work/1"));
        Assert.Equal(dou, await VacancyOf(t, "https://robota/2"));
        Assert.NotEqual(dou, await VacancyOf(t, "https://robota/3"));
        Assert.NotEqual(dou, await VacancyOf(t, "https://robota/4"));
        Assert.Equal(["exact", "fuzzy", "new", "new", "words"], await t.QueryAsync<string>(
            "select match_method from postings where url <> 'https://dou/1' order by match_method"));
        Assert.True(await t.ScalarAsync<float>("select match_score from postings where url = 'https://robota/2'") >= 0.8f);
    }

    [DbFact]
    public async Task Listing_without_company_matches_only_an_unambiguous_twin_on_another_site()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("p",
        [
            P("dou", "https://dou/1", "Senior .NET Developer", "Acme"),
            P("dou", "https://dou/2", "Embedded C Developer", "Beta"),
            P("robota", "https://robota/2", "Embedded C Developer", "Gamma")
        ]);

        await writer.RecordAsync("p",
        [
            P("djinni", "https://djinni/1", "Senior .NET Developer", "", T0.AddDays(1)),       // one candidate -> joins
            P("djinni", "https://djinni/2", "Embedded C Developer", "", T0.AddDays(1)),        // two candidates -> new
            P("djinni", "https://djinni/3", "Senior .NET Developer", "", T0.AddDays(10),       // published too far -> new
              published: new DateTimeOffset(T0.AddDays(10)))
        ]);

        Assert.Equal(await VacancyOf(t, "https://dou/1"), await VacancyOf(t, "https://djinni/1"));
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*) from postings where vacancy_id = (select vacancy_id from postings where url = 'https://djinni/2')"));
        Assert.Equal(1, await t.ScalarAsync<int>("select count(*) from postings where vacancy_id = (select vacancy_id from postings where url = 'https://djinni/3')"));
    }

    [DbFact]
    public async Task Vacancy_without_company_takes_it_from_a_later_listing()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("p", [P("djinni", "https://djinni/1", "Senior .NET Developer", "")]);

        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Senior .NET Developer", "Acme", T0.AddDays(1))]);

        Assert.Equal(await VacancyOf(t, "https://djinni/1"), await VacancyOf(t, "https://dou/1"));
        Assert.Equal("acme", await t.ScalarAsync<string>("select company_key from vacancies"));
    }

    [DbFact]
    public async Task Match_window_is_respected()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme")]);

        await writer.RecordAsync("p", [P("dou", "https://dou/2", "Dev", "Acme", T0 + PostingWriter.MatchWindow + TimeSpan.FromDays(1))]);

        Assert.Equal(2, await t.ScalarAsync<int>("select count(*) from vacancies"));
    }

    [DbFact]
    public async Task Legacy_url_keeps_first_seen_and_mark()
    {
        await using var t = await TestDatabase.CreateAsync();
        await t.ExecAsync("""
            insert into legacy_seen (url, first_seen, status, status_at, status_note)
            values ('https://dou/1', '2026-09-01T00:00:00Z', 'hidden', '2026-09-02T00:00:00Z', null)
            """);

        await new PostingWriter(t.Db).RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme")]);

        var sept1 = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(sept1, await t.ScalarAsync<DateTime>("select first_seen from postings"));
        Assert.Equal(sept1, await t.ScalarAsync<DateTime>("select first_seen from posting_profiles"));
        Assert.Equal("hidden", await t.ScalarAsync<string>("select status from user_marks"));
    }

    [DbFact]
    public async Task Failed_source_keeps_its_listings_active()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);
        var queries = new VacancyQueries(t.Db);
        await writer.RecordAsync("p", [P("dou", "https://dou/1", "Dev", "Acme"), P("robota", "https://robota/1", "QA", "Beta")]);
        await writer.MarkFetchAsync("p", "dou", T0, null);
        await writer.MarkFetchAsync("p", "robota", T0, null);

        // Next run: dou works and no longer lists dou/1; robota fails
        var t1 = T0.AddHours(4);
        await writer.RecordAsync("p", [P("dou", "https://dou/2", "Lead", "Gamma", t1)]);
        await writer.MarkFetchAsync("p", "dou", t1, null);
        await writer.MarkFetchAsync("p", "robota", t1, "403");

        var titles = (await queries.ProfileVacanciesAsync("p")).Select(v => v.Title).Order();
        Assert.Equal(["Lead", "QA"], titles);
        Assert.Equal("403", await t.ScalarAsync<string>("select last_error from source_fetches where source = 'robota'"));
    }

    [DbFact]
    public async Task Scan_run_is_logged_with_errors()
    {
        await using var t = await TestDatabase.CreateAsync();
        var writer = new PostingWriter(t.Db);

        var id = await writer.StartRunAsync(["dotnet-all", "ai"], T0);
        await writer.FinishRunAsync(id, T0.AddSeconds(40), 10, 2, 1, [new ScanError("drones", "work", "403")]);

        Assert.Equal("work", await t.ScalarAsync<string>("select errors->0->>'source' from scan_runs"));
        Assert.Equal(1, await t.ScalarAsync<int>("select vacancies_new from scan_runs"));
    }
}
