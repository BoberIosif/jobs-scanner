using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace JobsScanner.Sources;

// Official RSS feed: https://jobs.dou.ua/vacancies/feeds/
// Params combine: ?remote & ?search=бронювання & ?category=X & ?exp=0-1 (all verified live).
// Window is the latest 50 items per feed.
public class DouSource : IJobSource
{
    public string Id => "dou";

    public async Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http)
    {
        var opts = profile.Dou ?? new DouOptions();
        string?[] categories = opts.Categories is { Length: > 0 } ? opts.Categories : new string?[] { null };
        // `searches` (several requests) wins over the single `search`; null = no search term
        string?[] searches = opts.Searches is { Length: > 0 } ? opts.Searches : new[] { opts.Search };
        var result = new List<Vacancy>();

        foreach (var category in categories)
        foreach (var search in searches)
        {
            var query = new List<string>();
            if (profile.Remote) query.Add("remote");
            var searchTerms = new List<string>();
            if (!string.IsNullOrWhiteSpace(search)) searchTerms.Add(search.Trim());
            if (profile.Reservation) searchTerms.Add("бронювання");
            if (searchTerms.Count > 0)
                query.Add("search=" + Uri.EscapeDataString(string.Join(" ", searchTerms)));
            if (opts.BeginnersOnly) query.Add("exp=0-1");
            if (category != null) query.Add("category=" + Uri.EscapeDataString(category));

            var url = "https://jobs.dou.ua/vacancies/feeds/?" + string.Join("&", query);
            var xml = await http.GetStringAsync(url);
            var items = ParseFeed(xml, remoteFetch: profile.Remote).ToList();

            if (profile.Reservation)
            {
                // The query already required "бронювання"
                foreach (var v in items) v.Reservation = true;
            }
            else
            {
                // RSS descriptions are truncated and carry no reservation flag, so tag by running the
                // same query once more with "бронювання" added. Any reserved item in the main feed's
                // 50-item window is also inside this feed's 50 newest reserved items.
                var reservedQuery = query.Where(p => !p.StartsWith("search=")).ToList();
                reservedQuery.Add("search=" + Uri.EscapeDataString(string.Join(" ", searchTerms.Append("бронювання"))));
                var reservedXml = await http.GetStringAsync(
                    "https://jobs.dou.ua/vacancies/feeds/?" + string.Join("&", reservedQuery));
                var reservedUrls = ParseFeed(reservedXml, remoteFetch: profile.Remote).Select(v => v.Url).ToHashSet();
                // Union: DOU search hit (catches the employer's "бронювання" checkbox) OR text mention
                foreach (var v in items) v.Reservation = v.Reservation == true || reservedUrls.Contains(v.Url);
            }
            result.AddRange(items);
        }
        return result;
    }

    private IEnumerable<Vacancy> ParseFeed(string xml, bool remoteFetch)
    {
        var doc = XDocument.Parse(xml);
        foreach (var item in doc.Descendants("item"))
        {
            var title = item.Element("title")?.Value?.Trim() ?? "";
            var link = item.Element("link")?.Value?.Trim() ?? "";
            if (title == "" || link == "") continue;

            // DOU double-escapes entities in RSS titles ("R&amp;D", "від&nbsp;$6000") — decode once
            title = SalaryParser.Clean(System.Net.WebUtility.HtmlDecode(title));

            // Title format: "Role в Company[, $1500–2500][, City][, віддалено]".
            // The salary segment is optional and must not end up in the location: a location of
            // just "$1000–2000" would fail the city whitelist and silently drop the vacancy.
            string role = title, company = "", location = "", salary = "";
            var idx = title.LastIndexOf(" в ", StringComparison.Ordinal);
            if (idx > 0)
            {
                role = title[..idx];
                var parts = title[(idx + 3)..].Split(',').Select(p => p.Trim()).ToList();
                company = parts[0];
                var salaryPart = parts.Skip(1).FirstOrDefault(p => SalaryParser.Parse(p) != null);
                salary = salaryPart ?? "";
                location = string.Join(", ", parts.Skip(1).Where(p => p != salaryPart));
            }

            DateTimeOffset? published = null;
            if (DateTimeOffset.TryParse(item.Element("pubDate")?.Value, out var d)) published = d;

            // Strip the utm tail so URLs dedup/persist cleanly
            link = Regex.Replace(link, @"\?utm_source=\w+$", "");

            // RSS carries the full description; a text mention tags it even if DOU's search misses it
            var description = item.Element("description")?.Value ?? "";

            yield return new Vacancy
            {
                Source = Id, Url = link, Title = role,
                Company = company, Location = location, Salary = salary, Published = published,
                RemoteFetch = remoteFetch,
                Reservation = ReservationText.Mentions(description) || ReservationText.Mentions(role),
                Text = ReservationText.Plain(description)
            };
        }
    }
}
