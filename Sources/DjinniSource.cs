using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace JobsScanner.Sources;

// Public RSS: https://djinni.co/jobs/rss/ — accepts the same query params as the jobs listing.
// No structured "бронювання" filter exists on Djinni, so when a profile requires reservation
// we text-match the full item description (RSS carries full HTML descriptions).
// Window is the latest ~100 items per feed.
public class DjinniSource : IJobSource
{
    public string Id => "djinni";

    public async Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http)
    {
        var opts = profile.Djinni ?? new DjinniOptions();
        var result = new List<Vacancy>();
        string?[] keywordSets = opts.PrimaryKeywords is { Length: > 0 } ? opts.PrimaryKeywords : new string?[] { null };

        foreach (var keyword in keywordSets)
        {
            var query = new List<string>();
            if (profile.Remote) query.Add("employment=remote");
            if (keyword != null) query.Add("primary_keyword=" + Uri.EscapeDataString(keyword));
            foreach (var lvl in opts.ExpLevels ?? []) query.Add("exp_level=" + Uri.EscapeDataString(lvl));

            var url = "https://djinni.co/jobs/rss/?" + string.Join("&", query);
            var xml = await http.GetStringAsync(url);

            var doc = XDocument.Parse(xml);
            foreach (var item in doc.Descendants("item"))
            {
                var title = item.Element("title")?.Value?.Trim() ?? "";
                var link = item.Element("link")?.Value?.Trim() ?? "";
                if (title == "" || link == "") continue;

                var description = item.Element("description")?.Value ?? "";
                if (opts.TextFilter is { Length: > 0 } words &&
                    !MentionsAny(title, words) && !MentionsAny(ReservationText.Plain(description), words))
                    continue;
                if (profile.Reservation &&
                    !MentionsReservation(description) && !MentionsReservation(title))
                    continue;

                DateTimeOffset? published = null;
                if (DateTimeOffset.TryParse(item.Element("pubDate")?.Value, out var d)) published = d;

                string role = title, company = "";
                foreach (var separator in new[] { " в ", " at " })
                {
                    var idx = title.LastIndexOf(separator, StringComparison.Ordinal);
                    if (idx > 0) { role = title[..idx]; company = title[(idx + separator.Length)..].Trim(); break; }
                }

                result.Add(new Vacancy
                {
                    Source = Id, Url = link, Title = role,
                    Company = company, Location = profile.Remote ? "віддалено" : "", Published = published,
                    RemoteFetch = profile.Remote,
                    // RSS carries the full description, so the text check is reliable enough
                    Reservation = MentionsReservation(description) || MentionsReservation(title),
                    Text = ReservationText.Plain(description)
                });
            }
        }
        return result;
    }

    // Whole words, so "Go" does not match "good"; works for "C#" and "C++" too
    internal static bool MentionsAny(string text, string[] words) => words.Any(w => Regex.IsMatch(text,
        @"(?<![\p{L}\d])" + Regex.Escape(w.Trim()) + @"(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    // Shared matcher (booking context and negations excluded) — see ReservationText
    internal static bool MentionsReservation(string text) => ReservationText.Mentions(text);
}
