using JobsScanner.Db;
using JobsScanner.Sources;

namespace JobsScanner;

public sealed record ProfileScanResult(string ProfileId, int Postings, int NewVacancies, List<ScanError> Errors);

public sealed record ScanSummary(List<ProfileScanResult> Profiles, Dictionary<string, (int TitleCache, int Pending)> Verdicts);

// One scan: fetch every source of every profile, write the listings into the DB (matching them to
// vacancies), then give new vacancies the verdicts that need no AI (title cache). Prints a short
// log; the vacancy lists themselves are in the UI and in `--report`.
public sealed class ScanPipeline(
    VacancyDb db, IReadOnlyDictionary<string, IJobSource> sources, HttpClient http,
    Tagger tagger, TextWriter output)
{
    public const long ScanLock = 7177003;

    public async Task<ScanSummary> RunAsync(IReadOnlyList<Profile> profiles, DateTime? at = null)
    {
        // One scan at a time across processes: the cron scan and searches started from the UI
        await using var scanLock = await db.LockAsync(ScanLock);
        // After the wait, so that scan times never go back
        var runAt = at ?? DateTime.UtcNow;
        var writer = new PostingWriter(db);
        var runId = await writer.StartRunAsync(profiles.Select(p => p.Id), runAt);
        var results = new List<ProfileScanResult>();
        int seen = 0, newPostings = 0;

        foreach (var profile in profiles)
        {
            output.WriteLine();
            output.WriteLine($"━━━ {profile.Title}");
            var vacancies = new List<Vacancy>();
            var okSources = new List<string>();
            var errors = new List<ScanError>();
            var counts = new List<string>();
            foreach (var sourceId in profile.Sources)
            {
                if (!sources.TryGetValue(sourceId, out var source))
                {
                    counts.Add($"[{sourceId}] невідоме джерело");
                    continue;
                }
                try
                {
                    var fetched = await source.FetchAsync(profile, http);
                    vacancies.AddRange(fetched);
                    okSources.Add(sourceId);
                    counts.Add($"[{sourceId}] {fetched.Count}");
                }
                catch (Exception ex)
                {
                    errors.Add(new ScanError(profile.Id, sourceId, ex.Message));
                    counts.Add($"[{sourceId}] ПОМИЛКА: {ex.Message}");
                    await writer.MarkFetchAsync(profile.Id, sourceId, runAt, ex.Message);
                }
            }
            output.WriteLine("  " + string.Join(" · ", counts));

            vacancies = Filter(profile, vacancies).ToList();
            // A listing is shared by profiles, so it always gets all its tags; which of them a profile
            // shows is decided when reading (VisibleTags)
            foreach (var v in vacancies) v.Tags = tagger.Tag(v);

            var r = await writer.RecordAsync(profile.Id, vacancies.Select(v => PostingInput.FromScan(v, runAt)));
            // Only now: the listings seen at runAt become the profile's current list for these sources
            foreach (var sourceId in okSources)
                await writer.MarkFetchAsync(profile.Id, sourceId, runAt, error: null);

            seen += r.Seen;
            newPostings += r.NewPostings;
            var newForProfile = await NewForProfileAsync(profile.Id, runAt);
            output.WriteLine($"  оголошень {r.Seen}, нових оголошень {r.NewPostings}, нових вакансій у профілі {newForProfile}" +
                             (r.Attached > 0 ? $" (приєднано до відомих: {r.Attached})" : ""));
            results.Add(new ProfileScanResult(profile.Id, r.Seen, newForProfile, errors));
        }

        var verdicts = new VerdictService(db);
        var verdictSummary = new Dictionary<string, (int, int)>();
        foreach (var profile in profiles.Where(p => p.Judged))
        {
            var version = profile.RulesVersion;
            var cached = await verdicts.ApplyTitleCacheAsync(profile.Id, version, DateTime.UtcNow);
            var pending = await verdicts.CountUnjudgedAsync(profile.Id, version);
            verdictSummary[profile.Id] = (cached, pending);
        }
        if (verdictSummary.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("Вердикти: " + string.Join(", ",
                verdictSummary.Select(kv => $"{kv.Key} — кеш {kv.Value.Item1}, чекають ШІ {kv.Value.Item2}")));
        }

        await writer.FinishRunAsync(runId, DateTime.UtcNow, seen, newPostings,
            results.Sum(x => x.NewVacancies), results.SelectMany(x => x.Errors));
        return new ScanSummary(results, verdictSummary);
    }

    private async Task<int> NewForProfileAsync(string profileId, DateTime runAt)
    {
        var views = await new VacancyQueries(db).ProfileVacanciesAsync(profileId);
        return views.Count(v => v.ProfileFirstSeen >= runAt);
    }

    // Only listings with a web link (it ends up in an href in the UI); non-remote vacancies must be in a
    // whitelisted city (when the profile defines a whitelist)
    public static IEnumerable<Vacancy> Filter(Profile profile, IEnumerable<Vacancy> vacancies)
    {
        vacancies = vacancies.Where(v => IsWebUrl(v.Url));
        if (profile.CityWhitelist is { Length: > 0 } whitelist) vacancies = vacancies.Where(v => IsLocationAllowed(v, whitelist));
        return profile.OfficeOnly ? vacancies.Where(v => !IsRemoteOnly(v)) : vacancies;
    }

    public static bool IsWebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);

    // "tags" of a profile: absent = none, ["*"] = all, or a list of ids
    public static IEnumerable<string> VisibleTags(Profile profile, IEnumerable<string> tags) =>
        profile.Tags is not { Length: > 0 } wanted ? []
        : wanted.Contains("*") ? tags : tags.Where(t => wanted.Contains(t));

    public static bool IsRemoteOnly(Vacancy v) =>
        v.Location.Split(',').Select(s => s.Trim()).Where(s => s != "").ToList() is { Count: > 0 } parts &&
        parts.All(s => s.Contains("віддалено", StringComparison.OrdinalIgnoreCase));

    public static bool IsLocationAllowed(Vacancy v, string[] whitelist)
    {
        if (v.RemoteFetch) return true;
        if (string.IsNullOrWhiteSpace(v.Location)) return true; // unknown — let the reader judge
        if (v.Location.Contains("віддалено", StringComparison.OrdinalIgnoreCase)) return true;
        // Exact per-segment match so "Київ" doesn't match "Бровари, Київська область"
        return v.Location.Split(',')
            .Select(s => s.Trim())
            .Any(segment => whitelist.Any(city => segment.Equals(city, StringComparison.OrdinalIgnoreCase)));
    }
}
