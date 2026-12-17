using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobsScanner.Db;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobsScanner;

// Review UI: `--ui` serves wwwroot/index.html on http://localhost:5177 with a JSON API over the DB.
// `--lan` binds all interfaces (Docker / server behind Caddy); `--no-browser` skips opening a browser.
public static class UiServer
{
    public const int Port = 5177;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private record StatusRequest(long Id, string? Status, string? Note);
    private record MergeRequest(long From, long Into);
    private record SplitRequest(long PostingId);
    private record ReportRequest(long Id, string? Profile, string? Reason, string? Note);

    public static async Task<int> RunAsync(string baseDir, VacancyDb db, bool lan, bool openBrowser)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(lan ? $"http://0.0.0.0:{Port}" : $"http://localhost:{Port}");
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 256 * 1024);
        // JOBS_UI_NO_SEARCH: pages only, no previews or searches (a local UI must not go to the job sites)
        var search = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JOBS_UI_NO_SEARCH"));
        var worker = new ScanWorker(db, baseDir, Sources.SharedFetchHandler.CreateClient(), search ? Sources.SharedFetchHandler.AllSources() : []);
        if (search) builder.Services.AddHostedService(_ => worker);
        var app = builder.Build();
        var auth = UiAuth.FromEnvironment(db, required: lan);
        auth.UseMiddleware(app);
        Console.WriteLine(auth.Enabled ? "Auth: accounts (and link keys, if set)" : "Auth: off (local UI without keys)");
        Map(app, baseDir, db, auth, worker);

        var url = $"http://localhost:{Port}/";
        Console.WriteLine($"Review UI: {url}  (Ctrl+C to stop)");
        if (openBrowser)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* no browser available — the URL is printed anyway */ }
        }
        await app.RunAsync();
        return 0;
    }

    public static void Map(WebApplication app, string baseDir, VacancyDb db, UiAuth auth, ScanWorker worker)
    {
        var queries = new VacancyQueries(db);
        var curation = new Curation(db);
        var store = new ProfileStore(db);
        var accounts = new Accounts(db);
        var queue = new ScanQueue(db);
        var reports = new VacancyReports(db);
        ApiAccounts.Map(app, db, auth, Json);
        ApiProfiles.Map(app, db, worker, Json);

        // Read from disk on every request, so HTML can be updated without a rebuild
        IResult Page(string file, string type = "text/html") =>
            Results.Content(File.ReadAllText(Path.Combine(baseDir, "wwwroot", file)), type + "; charset=utf-8");
        app.MapGet("/", () => Page("index.html"));
        app.MapGet("/login", () => Page("auth.html"));
        app.MapGet("/join", () => Page("auth.html"));
        app.MapGet("/reset", () => Page("auth.html"));
        app.MapGet("/profiles", () => Page("profiles.html"));
        app.MapGet("/people", (HttpContext ctx) => UiAuth.Of(ctx).IsAdmin ? Page("people.html") : Results.Redirect("/"));
        app.MapGet("/common.css", () => Page("common.css", "text/css"));
        // The old phone page is now the same responsive page
        app.MapGet("/m", () => Results.Redirect("/"));

        // The viewer, their profiles (the owner also gets everyone else's), tag definitions
        app.MapGet("/api/meta", async (HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            var rows = (await store.ListAsync()).Where(p => p.Enabled && auth.MaySee(viewer, p)).ToList();
            var tags = Tagger.Load(Path.Combine(baseDir, "tags.json")).Rules.Select(r => new { r.Id, r.Label, r.Kind });
            var counts = (await queries.ProfileCountsAsync()).ToDictionary(c => c.ProfileId);
            var scans = await queue.StatesAsync();
            return Results.Json(new
            {
                ReadOnly = viewer.IsGuest, viewer.IsAdmin, viewer.Login, Tags = tags,
                NoPassword = viewer.IsAdmin && (await accounts.GetAsync(Accounts.OwnerId))?.HasPassword == false,
                OpenReports = viewer.IsAdmin ? (await reports.OpenAsync()).Count : 0,
                Reasons = VacancyReports.Reasons.Select(r => new { r.Id, r.Label }),
                Profiles = rows.Select(row =>
                {
                    var p = row.ToProfile();
                    return new
                    {
                        p.Id, p.Title, p.Report, p.Judged, UiHiddenTags = p.UiHiddenTags ?? [],
                        Mine = row.OwnerId == viewer.UserId, row.OwnerLogin, row.Paused,
                        Searching = scans.GetValueOrDefault(p.Id) is { FinishedAt: null },
                        Active = counts.GetValueOrDefault(p.Id)?.Active ?? 0, New = counts.GetValueOrDefault(p.Id)?.New ?? 0
                    };
                })
            }, Json);
        });

        app.MapGet("/api/vacancies", async (HttpContext ctx, string profile, string? marked) =>
        {
            var viewer = UiAuth.Of(ctx);
            var row = await store.GetAsync(profile);
            if (row is not { Enabled: true } || !auth.MaySee(viewer, row)) return Results.NotFound();

            var lastScan = await queries.LastScanAsync(row.Id);
            // A guest never sees marks, so marked-only history is not for them either
            var views = await queries.ProfileVacanciesAsync(row.Id, includeMarked: !viewer.IsGuest && marked is "1" or "true");
            return Results.Json(new
            {
                Profile = row.Id,
                LastScan = lastScan,
                // The owner looks at another person's profile and marks without changing them
                ReadOnly = viewer.IsGuest || row.OwnerId != viewer.UserId,
                Vacancies = views.Select(v => ToDto(v, row.ToProfile(), !viewer.IsGuest, lastScan))
            }, Json);
        });

        app.MapPost("/api/status", async (StatusRequest req, HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            if (viewer.IsGuest) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (req.Status != null && !Curation.Statuses.Contains(req.Status))
                return Results.BadRequest($"status must be one of: {string.Join(", ", Curation.Statuses)} or null");
            return await curation.SetStatusAsync(viewer.UserId, req.Id, req.Status, req.Note, DateTime.UtcNow)
                ? Results.Ok(new { req.Id, req.Status })
                : Results.NotFound();
        });

        app.MapPost("/api/report", async (ReportRequest req, HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            if (viewer.IsGuest) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var row = await store.GetAsync(req.Profile ?? "");
            if (row == null || row.OwnerId != viewer.UserId) return Results.NotFound();
            var error = await reports.AddAsync(viewer.UserId, req.Id, row.Id, req.Reason ?? "", (req.Note ?? "").Trim(), DateTime.UtcNow);
            return error == null ? Results.Ok(new { req.Id }) : ApiAccounts.Problem(error);
        });

        // Cards are shared by everyone, so only the owner rearranges them
        app.MapPost("/api/merge", async (MergeRequest req, HttpContext ctx) =>
        {
            if (!UiAuth.Of(ctx).IsAdmin) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                await curation.MergeAsync(req.From, req.Into);
                return Results.Ok(new { req.Into });
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        app.MapPost("/api/split", async (SplitRequest req, HttpContext ctx) =>
        {
            if (!UiAuth.Of(ctx).IsAdmin) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Ok(new { Id = await curation.SplitAsync(req.PostingId) }); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });
    }

    private static object ToDto(VacancyView v, Profile profile, bool withMarks, DateTime? lastScan)
    {
        var main = v.Main;
        var active = v.Postings.Where(p => p.Active).DefaultIfEmpty(main).ToList();
        return new
        {
            v.Id, v.Title, v.Company,
            FirstSeen = v.ProfileFirstSeen,
            IsNew = lastScan != null && v.ProfileFirstSeen >= lastScan,
            v.Active,
            Changed = v.ContentChanged,
            Published = v.Published,
            Salary = main.Salary, main.SalaryMin, main.SalaryMax, main.SalaryCurrency,
            Reservation = v.Postings.Any(p => p.Reservation == true) ? true : v.Postings.All(p => p.Reservation == null) ? (bool?)null : false,
            Tags = ScanPipeline.VisibleTags(profile, v.Postings.SelectMany(p => p.Tags).Distinct()),
            Rubrics = v.Postings.SelectMany(p => p.Rubrics).Distinct(),
            Locations = active.Select(p => p.Location).Where(l => l != "").Distinct(),
            v.Verdict, v.Priority, v.VerdictReason, v.VerdictMethod,
            Status = withMarks ? v.Status : null,
            StatusAt = withMarks ? v.StatusAt : null,
            Note = withMarks ? v.StatusNote : null,
            Postings = v.Postings
                .OrderByDescending(p => p.Active).ThenBy(p => p.Source).ThenByDescending(p => p.Published ?? p.FirstSeen)
                .Select(p => new { p.Id, p.Source, p.Url, p.Title, p.Location, p.Salary, p.Published, p.Active, p.FirstSeen })
        };
    }
}
