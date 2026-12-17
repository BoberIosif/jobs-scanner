using System.Text;
using System.Text.Json;
using JobsScanner;
using JobsScanner.Db;
using JobsScanner.Sources;

// Commands (all need JOBS_DB, a Postgres connection string; the schema is migrated on start):
//   [profile ids...]                      scan all active profiles (or only the given ones)
//   --ui [--lan] [--no-browser]           review UI on :5177
//   --db-migrate                          apply schema migrations only
//   --db-import                           one-time move of the old JSON files into an empty DB
//   --pending [--limit N]                 JSON of vacancies waiting for an AI verdict (+ the rules)
//   --verdicts-import                     read the model's verdicts (JSON) from stdin
//   --report [--mark] [--digest] [--with-seen]   text report since the last marked report
Console.OutputEncoding = Encoding.UTF8;

// Config/data files live next to profiles.json: current dir, the binary dir, or any ancestor of
// the binary dir (bin/Debug/net10.0 -> project dir), so `dotnet run --project` works from anywhere.
var candidates = new List<string> { Environment.CurrentDirectory, AppContext.BaseDirectory };
for (var d = Directory.GetParent(AppContext.BaseDirectory); d != null; d = d.Parent) candidates.Add(d.FullName);
var baseDir = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "profiles.json")));
if (baseDir == null)
{
    Console.Error.WriteLine($"profiles.json not found near {Environment.CurrentDirectory} or {AppContext.BaseDirectory}");
    return 1;
}

await using var db = VacancyDb.FromEnvironment();
if (db == null)
{
    Console.Error.WriteLine($"{VacancyDb.EnvVar} is not set (Postgres connection string, see README.md)");
    return 1;
}

if (args.Contains("--db-migrate") || args.Contains("--db-import"))
    return await DbCommands.RunAsync(baseDir, db, import: args.Contains("--db-import"));

await db.MigrateAsync();
var store = new ProfileStore(db);
if (await store.SeedAsync(baseDir) is > 0 and var seeded)
    Console.Error.WriteLine($"Profiles and rules moved from files into the DB: {seeded}");
// Switched on, and their user has been around lately
var activeProfiles = await store.ActiveAsync();
var ownerProfiles = activeProfiles.Where(p => p.OwnerId == Accounts.OwnerId).ToList();

if (args.Contains("--ui"))
    return await UiServer.RunAsync(baseDir, db, lan: args.Contains("--lan"), openBrowser: !args.Contains("--no-browser"));

if (args.Contains("--pending"))
{
    var limitIdx = Array.IndexOf(args, "--limit");
    var limit = limitIdx >= 0 && limitIdx + 1 < args.Length && int.TryParse(args[limitIdx + 1], out var l) ? l : 200;
    var batch = await new VerdictService(db).PendingAsync(activeProfiles, limit);
    Console.WriteLine(JsonSerializer.Serialize(batch, new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    return 0;
}

if (args.Contains("--verdicts-import"))
{
    Console.InputEncoding = Encoding.UTF8;
    var input = await Console.In.ReadToEndAsync();
    VerdictBatch? batch;
    try { batch = JsonSerializer.Deserialize<VerdictBatch>(input); }
    catch (JsonException ex)
    {
        Console.Error.WriteLine($"Invalid JSON: {ex.Message}");
        return 1;
    }
    if (batch == null) { Console.Error.WriteLine("Empty input"); return 1; }

    var service = new VerdictService(db);
    var r = await service.ImportAsync(batch, activeProfiles, DateTime.UtcNow);
    // Same titles elsewhere in the profile get the new verdicts right away
    var cached = 0;
    foreach (var p in activeProfiles.Where(p => p.Judged))
        cached += await service.ApplyTitleCacheAsync(p.Id, p.RulesVersion, DateTime.UtcNow);
    Console.WriteLine($"Saved {r.Saved}, stale (rules changed) {r.Stale}, invalid {r.Invalid}, title cache {cached}");
    foreach (var problem in r.Problems) Console.WriteLine("  " + problem);
    return r.Invalid > 0 ? 2 : 0;
}

if (args.Contains("--report"))
{
    var now = DateTime.UtcNow;
    var writer = new ReportWriter(new VacancyQueries(db));
    Console.Write(await writer.BuildAsync(ownerProfiles, now, new ReportOptions(
        WithSeen: args.Contains("--with-seen"), Digest: args.Contains("--digest"),
        UiUrl: Environment.GetEnvironmentVariable("UI_PUBLIC_URL"))));
    if (args.Contains("--mark")) await writer.MarkAsync(now);
    return 0;
}

// Scan. Old flags (--show-seen from the pre-DB compose files) are accepted and ignored.
var profileFilter = args.Where(a => !a.StartsWith("--")).ToArray();
var profiles = profileFilter.Length > 0
    ? activeProfiles.Where(p => profileFilter.Contains(p.Id)).ToList()
    : activeProfiles;
if (profiles.Count == 0)
{
    Console.Error.WriteLine("No matching profiles. Available: " + string.Join(", ", activeProfiles.Select(p => p.Id)));
    return 1;
}

using var http = SharedFetchHandler.CreateClient();
var pipeline = new ScanPipeline(db, SharedFetchHandler.AllSources(), http, Tagger.Load(Path.Combine(baseDir, "tags.json")), Console.Out);
var summary = await pipeline.RunAsync(profiles);
Console.WriteLine();
Console.WriteLine($"Разом: нових вакансій {summary.Profiles.Sum(p => p.NewVacancies)}, " +
                  $"помилок джерел {summary.Profiles.Sum(p => p.Errors.Count)}.");
return 0;
