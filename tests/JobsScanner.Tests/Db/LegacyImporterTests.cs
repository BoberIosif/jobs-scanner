using JobsScanner.Db;

namespace JobsScanner.Tests.Db;

public sealed class LegacyImporterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("jobs-import-").FullName;

    public LegacyImporterTests()
    {
        File.WriteAllText(Path.Combine(_dir, "last-scan.json"), """
            { "scannedAt": "2026-11-14T08:00:00Z", "vacancies": [
              { "profile": "dotnet-all", "source": "dou", "url": "https://dou/1", "title": "Senior .NET Developer",
                "company": "Acme", "salary": "$5000", "published": "2026-11-13T18:00:00+02:00",
                "firstSeen": "2026-11-01T10:00:00Z", "rubrics": [], "tags": [] },
              { "profile": "dotnet-all", "source": "robota", "url": "https://robota/1", "title": "Senior .NET Developer",
                "company": "ACME", "firstSeen": "2026-11-02T10:00:00Z", "rubrics": ["IT"], "tags": [] },
              { "profile": "ai", "source": "dou", "url": "https://dou/1", "title": "Senior .NET Developer",
                "company": "Acme", "firstSeen": "2026-11-01T10:00:00Z", "rubrics": [], "tags": [] },
              { "profile": "ai", "source": "djinni", "url": "https://djinni/1", "title": "Prompt Engineer",
                "company": "", "firstSeen": null, "rubrics": [], "tags": [] }
            ]}
            """);
        File.WriteAllText(Path.Combine(_dir, "seen.json"), """
            { "https://dou/1": "2026-11-01T10:00:00Z", "https://robota/1": "2026-11-02T10:00:00Z",
              "https://djinni/1": "2026-11-03T10:00:00Z", "https://gone/1": "2026-09-01T10:00:00Z" }
            """);
        File.WriteAllText(Path.Combine(_dir, "status.json"), """
            { "https://robota/1": { "status": "applied", "at": "2026-11-05T10:00:00Z", "note": null },
              "https://dou/1":    { "status": "hidden",  "at": "2026-11-06T10:00:00Z", "note": "dup of https://x" },
              "https://gone/1":   { "status": "hidden",  "at": "2026-09-02T10:00:00Z", "note": null },
              "https://gone/2":   { "status": "hidden",  "at": "2026-09-03T10:00:00Z", "note": null } }
            """);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [DbFact]
    public async Task Imports_listings_vacancies_seen_urls_and_marks()
    {
        await using var t = await TestDatabase.CreateAsync();

        var r = await new LegacyImporter(t.Db).ImportAsync(_dir);

        // dou/1 + robota/1 are one vacancy (same title + company); dou/1 is in two profiles
        Assert.Equal(new LegacyImporter.Result(Postings: 3, Vacancies: 2, LegacySeen: 2, Statuses: 3), r);
        Assert.Equal(2, await t.ScalarAsync<int>("select count(*) from posting_profiles pp join postings p on p.id = pp.posting_id where p.url = 'https://dou/1'"));
        // explicit "applied" beats the newer propagated "dup of" mark
        Assert.Equal("applied", await t.ScalarAsync<string>("select m.status from user_marks m join postings p on p.vacancy_id = m.vacancy_id where p.url = 'https://dou/1'"));
        Assert.Equal(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
            await t.ScalarAsync<DateTime>("select first_seen from postings where url = 'https://dou/1'"));
        // djinni/1 had no firstSeen in last-scan.json: seen.json supplies it
        Assert.Equal(new DateTime(2026, 11, 3, 10, 0, 0, DateTimeKind.Utc),
            await t.ScalarAsync<DateTime>("select first_seen from postings where url = 'https://djinni/1'"));
        Assert.Equal(["https://gone/1", "https://gone/2"], await t.QueryAsync<string>("select url from legacy_seen where status = 'hidden' order by url"));
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from postings where content_hash <> ''"));
    }

    [DbFact]
    public async Task Imported_snapshot_is_the_current_list_of_each_profile()
    {
        await using var t = await TestDatabase.CreateAsync();
        await new LegacyImporter(t.Db).ImportAsync(_dir);

        var ai = await new VacancyQueries(t.Db).ProfileVacanciesAsync("ai");

        Assert.Equal(["Prompt Engineer", "Senior .NET Developer"], ai.Select(v => v.Title).Order());
        Assert.All(ai, v => Assert.True(v.Active));
    }

    [DbFact]
    public async Task Refuses_to_import_twice()
    {
        await using var t = await TestDatabase.CreateAsync();
        var importer = new LegacyImporter(t.Db);
        await importer.ImportAsync(_dir);

        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(_dir));
    }

    [DbFact]
    public async Task First_scan_after_import_does_not_flag_every_listing_as_changed()
    {
        await using var t = await TestDatabase.CreateAsync();
        await new LegacyImporter(t.Db).ImportAsync(_dir);

        var now = new DateTime(2026, 11, 14, 13, 0, 0, DateTimeKind.Utc);
        await new PostingWriter(t.Db).RecordAsync("dotnet-all",
            [new PostingInput("dou", "https://dou/1", "Senior .NET Developer", "Acme", "", "$5000", null, null, "full text", [], [], now, now)]);

        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from postings where content_changed is not null"));
        Assert.NotEqual("", await t.ScalarAsync<string>("select content_hash from postings where url = 'https://dou/1'"));
    }
}
