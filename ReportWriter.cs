using System.Globalization;
using System.Text;
using System.Text.Json;
using JobsScanner.Db;

namespace JobsScanner;

public sealed record ReportOptions(bool WithSeen = false, bool Digest = false, string? UiUrl = null);

// The text report (`--report`) that the scheduled task relays as is: what appeared since the previous
// marked report, per profile, with the verdicts already in the DB. No AI is needed to build it.
public sealed class ReportWriter(VacancyQueries queries)
{
    public const string CursorKey = "report_cursor";

    public static readonly Dictionary<string, string> SourceNames = new()
    {
        ["dou"] = "DOU", ["djinni"] = "Djinni", ["robota"] = "robota.ua", ["work"] = "work.ua"
    };

    public static readonly TimeZoneInfo Kyiv =
        TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Kyiv", out var tz) ? tz :
        TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Kiev", out tz) ? tz :
        TimeZoneInfo.FindSystemTimeZoneById("FLE Standard Time");

    public static DateTime ToKyiv(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Kyiv);

    public async Task<string> BuildAsync(IReadOnlyList<Profile> profiles, DateTime now, ReportOptions options)
    {
        var cursorText = await queries.GetStateAsync(CursorKey);
        var since = cursorText != null
            ? DateTime.Parse(cursorText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
            : now.AddHours(-24);

        var sb = new StringBuilder();
        sb.AppendLine($"Звіт: нове з {Fmt(since)} до {Fmt(now)} (Київ)");
        var ids = profiles.Select(p => p.Id).ToArray();
        AppendScanRuns(sb, await queries.ScanRunsSinceAsync(since, ids), ids);

        var todayStart = TimeZoneInfo.ConvertTimeToUtc(ToKyiv(now).Date, Kyiv);
        var digest = new List<(Profile Profile, VacancyView V)>();

        foreach (var profile in profiles)
        {
            // Inactive ones too when they appeared today: the digest lists what vanished during the day
            var withGone = await queries.ProfileVacanciesAsync(profile.Id, firstSeenSince: todayStart < since ? todayStart : since);
            var all = withGone.Where(v => v.Active).ToList();
            sb.AppendLine();
            sb.AppendLine($"━━━ {profile.Title}");

            var newOnes = all.Where(v => v.ProfileFirstSeen > since).ToList();
            // Nothing judges it, so listing everything new would drown the rest
            if (!profile.Judged)
            {
                sb.AppendLine($"  Тільки в UI: {all.Count} вакансій, нових {newOnes.Count}.");
                continue;
            }

            int applied = all.Count(v => v.Status == "applied"), hidden = all.Count(v => v.Status == "hidden");
            if (applied + hidden > 0) sb.AppendLine($"  Приховано зі звіту: відгукнувся {applied}, сховано {hidden}");

            var visible = all.Where(v => v.Status is not ("applied" or "hidden")).ToList();
            var fresh = visible.Where(v => v.ProfileFirstSeen > since).ToList();
            var shown = fresh.Where(Relevant).OrderBy(Order).ToList();
            var unjudged = fresh.Where(v => v.Verdict == null && v.Status != "star").ToList();
            var dropped = fresh.Where(v => v.Verdict == "drop" && v.Status != "star").ToList();
            var changed = visible.Where(v => v.ProfileFirstSeen <= since && v.ContentChanged > since && Relevant(v))
                .OrderBy(Order).ToList();
            var seenBefore = visible.Where(v => v.ProfileFirstSeen <= since && Relevant(v)).OrderBy(Order).ToList();

            var nothingNew = shown.Count + unjudged.Count + changed.Count == 0;
            if (nothingNew)
                sb.AppendLine($"  Нових немає (релевантних у моніторингу: {seenBefore.Count}).");

            Section(sb, "Нові", shown, Detailed);
            Section(sb, "Ще не оцінені ШІ", unjudged, Detailed);
            Section(sb, "Змінились (текст оголошення оновлено)", changed, Line);
            if (options.WithSeen) Section(sb, "Вже бачені", seenBefore, Line);
            else if (seenBefore.Count > 0 && !nothingNew) sb.AppendLine($"  Вже бачені релевантні: {seenBefore.Count} (список — в UI).");
            if (dropped.Count > 0)
                sb.AppendLine("  Відфільтровано ШІ серед нових: " + string.Join(", ", dropped.Select(v => v.Title)));
            // Older vacancies still without a verdict (backlog after the move to the DB or a rules change)
            var backlog = visible.Count(v => v.ProfileFirstSeen <= since && v.Verdict == null && v.Status != "star");
            if (backlog > 0) sb.AppendLine($"  Ще чекають оцінки ШІ (не нові): {backlog}.");

            digest.AddRange(withGone.Where(v => v.Status is not ("applied" or "hidden") && v.ProfileFirstSeen >= todayStart)
                .Select(v => (profile, v)));
        }

        if (options.Digest) AppendDigest(sb, digest, now);
        if (options.UiUrl != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Позначати вакансії (відгукнувся / сховати / ★): {options.UiUrl}");
        }
        return sb.ToString();
    }

    // Shown in the report: the model kept it or wants a check, or the user starred it
    private static bool Relevant(VacancyView v) => v.Status == "star" || v.Verdict is "keep" or "check";

    private static (int, int, int, long) Order(VacancyView v) => (
        v.Status == "star" ? 0 : 1,
        v.Verdict == "check" ? 1 : 0,
        v.Priority ?? 9,
        -v.ProfileFirstSeen.Ticks);

    private static void Section(StringBuilder sb, string title, List<VacancyView> items, Action<StringBuilder, VacancyView> line)
    {
        if (items.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine($"  {title} ({items.Count}):");
        foreach (var v in items) line(sb, v);
    }

    private static string Marks(VacancyView v) =>
        (v.Status == "star" ? "★ " : "") + v.Title + (v.Verdict == "check" ? "  (перевірити вимоги)" : "");

    private static void Detailed(StringBuilder sb, VacancyView v)
    {
        sb.AppendLine($"  • {Marks(v)}");
        var details = new[] { v.Company, Cities(v), v.Main.Salary }.Where(s => s != "").ToArray();
        if (details.Length > 0) sb.AppendLine("      " + string.Join(" · ", details));
        if (v.Verdict != null && !string.IsNullOrWhiteSpace(v.VerdictReason) && v.VerdictMethod == "ai")
            sb.AppendLine($"      ШІ: {v.VerdictReason}");
        foreach (var g in v.Postings.Where(p => p.Active).DefaultIfEmpty(v.Main).GroupBy(p => p.Source))
        {
            var first = g.OrderByDescending(p => p.Published ?? p.FirstSeen).First();
            sb.AppendLine($"      {SourceNames.GetValueOrDefault(g.Key, g.Key)}: {first.Url}" + (g.Count() > 1 ? $" (+{g.Count() - 1} у інших містах)" : ""));
        }
    }

    private static void Line(StringBuilder sb, VacancyView v)
    {
        var parts = new[] { Marks(v), v.Company, v.Main.Salary, v.Main.Url }.Where(s => s != "");
        sb.AppendLine("  • " + string.Join(" — ", parts));
    }

    private static string Cities(VacancyView v)
    {
        var cities = v.Postings.Where(p => p.Active).Select(p => p.Location).Where(l => l != "").Distinct().ToList();
        return cities.Count <= 3 ? string.Join("; ", cities) : string.Join("; ", cities.Take(3)) + $" (+{cities.Count - 3})";
    }

    private static void AppendScanRuns(StringBuilder sb, List<VacancyQueries.ScanRunRow> runs, string[] profileIds)
    {
        if (runs.Count == 0)
        {
            sb.AppendLine("УВАГА: за цей період не було жодного скану.");
            return;
        }
        var parts = runs.Select(r => Fmt(r.StartedAt, "HH:mm") + (r.FinishedAt == null ? " (не завершився)" : ""));
        sb.AppendLine($"Скани: {string.Join(", ", parts)}");
        var errors = runs.SelectMany(r => JsonSerializer.Deserialize<List<ScanError>>(r.Errors, JsonSerializerOptions.Web) ?? [])
            .Where(e => profileIds.Contains(e.Profile))
            .GroupBy(e => (e.Source, e.Error)).Select(g => $"{g.Key.Source} ({g.Key.Error})").ToList();
        if (errors.Count > 0) sb.AppendLine("Помилки джерел: " + string.Join("; ", errors));
    }

    private static void AppendDigest(StringBuilder sb, List<(Profile Profile, VacancyView V)> today, DateTime now)
    {
        sb.AppendLine();
        sb.AppendLine($"━━━ Сводка за день {ToKyiv(now):dd.MM.yyyy}");
        var judged = today.Where(x => x.Profile.Judged).ToList();
        if (judged.Count == 0)
        {
            sb.AppendLine("  За день нових вакансій не було.");
            return;
        }
        var relevant = judged.Where(x => Relevant(x.V)).ToList();
        foreach (var g in relevant.GroupBy(x => x.Profile))
        {
            sb.AppendLine($"  {g.Key.Title}:");
            foreach (var (_, v) in g.OrderBy(x => Order(x.V))) Line(sb, v);
        }
        var gone = relevant.Where(x => !x.V.Active).ToList();
        if (gone.Count > 0)
            sb.AppendLine("  Зникли з фідів протягом дня: " + string.Join(", ", gone.Select(x => x.V.Main.Url)));
        sb.AppendLine($"  Всього нових за день: {judged.Count} (релевантних: {relevant.Count})");
    }

    private static string Fmt(DateTime utc, string format = "dd.MM HH:mm") => ToKyiv(utc).ToString(format, CultureInfo.InvariantCulture);

    public Task MarkAsync(DateTime now) => queries.SetStateAsync(CursorKey, now.ToString("O", CultureInfo.InvariantCulture));
}
