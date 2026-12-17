using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;

namespace JobsScanner.Db;

// One-time move of the pre-DB JSON data files into an empty DB (`--db-import`):
//   last-scan.json -> postings / vacancies / posting_profiles / source_fetches (no descriptions in that file)
//   seen.json      -> legacy_seen for URLs that have no listing details
//   status.json    -> the owner's marks (and legacy_seen for URLs without a listing)
// The JSON files are only read, never changed.
public sealed class LegacyImporter(VacancyDb db)
{
    public sealed record Result(int Postings, int Vacancies, int LegacySeen, int Statuses);

    // Shapes of the old files (ScanCache / StatusStore before phase 4)
    private sealed class LastScanFile
    {
        [JsonPropertyName("scannedAt")] public DateTime? ScannedAt { get; set; }
        [JsonPropertyName("vacancies")] public List<LastScanEntry> Vacancies { get; set; } = [];
    }

    private sealed class LastScanEntry
    {
        [JsonPropertyName("profile")] public string Profile { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "";
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("company")] public string Company { get; set; } = "";
        [JsonPropertyName("location")] public string Location { get; set; } = "";
        [JsonPropertyName("salary")] public string Salary { get; set; } = "";
        [JsonPropertyName("published")] public DateTimeOffset? Published { get; set; }
        [JsonPropertyName("firstSeen")] public DateTime? FirstSeen { get; set; }
        [JsonPropertyName("reservation")] public bool? Reservation { get; set; }
        [JsonPropertyName("rubrics")] public List<string> Rubrics { get; set; } = [];
        [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
    }

    public sealed class StatusEntry
    {
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("at")] public DateTime At { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
    }

    private static readonly string[] KnownStatuses = ["applied", "hidden", "star"];

    public async Task<Result> ImportAsync(string baseDir)
    {
        await using (var conn = await db.OpenAsync())
            if (await conn.ExecuteScalarAsync<long>("select count(*) from postings") > 0)
                throw new InvalidOperationException("postings is not empty — import runs only once, into an empty DB");

        var lastScan = Read<LastScanFile>(baseDir, "last-scan.json") ?? new LastScanFile();
        var seen = Read<Dictionary<string, DateTime>>(baseDir, "seen.json") ?? [];
        var statuses = (Read<Dictionary<string, StatusEntry>>(baseDir, "status.json") ?? [])
            .Where(kv => KnownStatuses.Contains(kv.Value.Status))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // seen.json first, so the writer picks up the original first-seen time of every URL
        await using (var conn = await db.OpenAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            foreach (var (url, at) in seen)
                await conn.ExecuteAsync(
                    "insert into legacy_seen (url, first_seen) values (@url, @at) on conflict (url) do nothing",
                    new { url, at = Utc(at) }, tx);
            await tx.CommitAsync();
        }

        var scannedAt = Utc(lastScan.ScannedAt ?? DateTime.UtcNow);
        var writer = new PostingWriter(db);
        // Oldest first, so a vacancy keeps the title/company of its first listing
        foreach (var group in lastScan.Vacancies.OrderBy(e => e.FirstSeen ?? scannedAt).GroupBy(e => e.Profile))
        {
            await writer.RecordAsync(group.Key, group.Select(e => new PostingInput(
                e.Source, e.Url, e.Title, e.Company, e.Location, e.Salary, e.Published, e.Reservation,
                Description: "", e.Rubrics, e.Tags,
                FirstSeen: Utc(e.FirstSeen ?? scannedAt), LastSeen: scannedAt, HashKnown: false)));
            // The snapshot is the profile's current list: mark its sources as fetched at that time
            foreach (var source in group.Select(e => e.Source).Distinct())
                await writer.MarkFetchAsync(group.Key, source, scannedAt, error: null);
        }

        await using (var conn = await db.OpenAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            // Listings now in the DB no longer need their legacy row
            await conn.ExecuteAsync("delete from legacy_seen where url in (select url from postings)", transaction: tx);
            await ImportStatusesAsync(conn, tx, statuses);
            await tx.CommitAsync();
        }

        await using var c = await db.OpenAsync();
        return new Result(
            await c.ExecuteScalarAsync<int>("select count(*) from postings"),
            await c.ExecuteScalarAsync<int>("select count(*) from vacancies"),
            await c.ExecuteScalarAsync<int>("select count(*) from legacy_seen"),
            await c.ExecuteScalarAsync<int>("select count(*) from user_marks")
            + await c.ExecuteScalarAsync<int>("select count(*) from legacy_seen where status is not null"));
    }

    // A vacancy takes the status of its listings' URLs: an explicit mark beats one the old scanner
    // propagated to a duplicate ("dup of ..."), then the newest wins. URLs without a listing keep
    // their mark in legacy_seen, so it applies if the vacancy comes back.
    private static async Task ImportStatusesAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx,
        IReadOnlyDictionary<string, StatusEntry> statuses)
    {
        var links = await conn.QueryAsync<(string Url, long VacancyId)>("select url, vacancy_id from postings", transaction: tx);
        var perVacancy = links
            .Where(l => statuses.ContainsKey(l.Url))
            .GroupBy(l => l.VacancyId)
            .Select(g => (Id: g.Key, S: g.Select(l => statuses[l.Url])
                .OrderBy(s => s.Note?.StartsWith("dup of ") ?? false)
                .ThenByDescending(s => s.At)
                .First()));
        foreach (var (id, s) in perVacancy)
            await conn.ExecuteAsync(
                """
                insert into user_marks (user_id, vacancy_id, status, status_at, note)
                values (@OwnerId, @id, @Status, @At, @Note)
                on conflict (user_id, vacancy_id) do update set
                    status = excluded.status, status_at = excluded.status_at, note = excluded.note
                """, new { Accounts.OwnerId, id, s.Status, At = Utc(s.At), s.Note }, tx);

        var inDb = links.Select(l => l.Url).ToHashSet();
        foreach (var (url, s) in statuses.Where(kv => !inDb.Contains(kv.Key)))
            await conn.ExecuteAsync("""
                insert into legacy_seen (url, first_seen, status, status_at, status_note)
                values (@url, @At, @Status, @At, @Note)
                on conflict (url) do update set status = excluded.status, status_at = excluded.status_at,
                                                status_note = excluded.status_note
                """, new { url, s.Status, At = Utc(s.At), s.Note }, tx);
    }

    private static T? Read<T>(string dir, string file)
    {
        var path = Path.Combine(dir, file);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default;
    }

    private static DateTime Utc(DateTime d) => d.Kind switch
    {
        DateTimeKind.Utc => d,
        DateTimeKind.Local => d.ToUniversalTime(),
        _ => DateTime.SpecifyKind(d, DateTimeKind.Utc)
    };
}
