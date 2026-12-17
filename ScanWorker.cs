using JobsScanner.Db;
using JobsScanner.Sources;
using Microsoft.Extensions.Hosting;

namespace JobsScanner;

// Runs the searches queued from the UI, one at a time, and the previews of profiles being edited
public sealed class ScanWorker(VacancyDb db, string baseDir, HttpClient http, IReadOnlyDictionary<string, IJobSource> sources) : BackgroundService
{
    private readonly ScanQueue _queue = new(db);
    private readonly ProfileStore _profiles = new(db);
    private readonly SemaphoreSlim _previews = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await _queue.CloseInterruptedAsync(DateTime.UtcNow);
        while (!stop.IsCancellationRequested)
        {
            var worked = false;
            try { worked = await RunNextAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"Search queue: {ex.Message}"); }
            try { await Task.Delay(TimeSpan.FromSeconds(worked ? 0.1 : 3), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    // False when nothing is waiting
    public async Task<bool> RunNextAsync()
    {
        if (await _queue.TakeAsync(DateTime.UtcNow) is not { } next) return false;
        string? error = null;
        try
        {
            var row = await _profiles.GetAsync(next.ProfileId);
            if (row is { Enabled: true, Paused: false })
            {
                var pipeline = new ScanPipeline(db, sources, http, Tagger.Load(Path.Combine(baseDir, "tags.json")), new StringWriter());
                var result = await pipeline.RunAsync([row.ToProfile()]);
                var failed = result.Profiles.SelectMany(p => p.Errors).Select(e => e.Source).Distinct().ToList();
                if (failed.Count > 0) error = "не відповіли: " + string.Join(", ", failed.Select(s => ReportWriter.SourceNames.GetValueOrDefault(s, s)));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Search of {next.ProfileId}: {ex.Message}");
            error = "пошук не вдався";
        }
        await _queue.FinishAsync(next.Id, DateTime.UtcNow, error);
        return true;
    }

    public sealed record PreviewSource(string Source, int Count, string? Error, string[] Titles);

    // What the profile would find now, per site. Nothing is stored.
    public async Task<List<PreviewSource>> PreviewAsync(Profile profile)
    {
        await _previews.WaitAsync();
        try
        {
            var result = new List<PreviewSource>();
            foreach (var id in profile.Sources.Distinct().Where(sources.ContainsKey))
                try
                {
                    var found = ScanPipeline.Filter(profile, await sources[id].FetchAsync(profile, http)).DistinctBy(v => v.Url).ToList();
                    result.Add(new PreviewSource(id, found.Count, null, found.Take(5).Select(v => v.Title).ToArray()));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Preview {id}: {ex.Message}");
                    result.Add(new PreviewSource(id, 0, "сайт не відповів", []));
                }
            return result;
        }
        finally { _previews.Release(); }
    }
}
