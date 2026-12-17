using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace JobsScanner.Sources;

// work.ua has no API/RSS, but pages are fully server-rendered classic HTML.
// Real structured reservation filter: ?deferment=1. Remote = /jobs-remote[-keywords]/ path.
// robots.txt asks for Crawl-delay: 2 — we make at most a couple of requests per run.
public class WorkSource : IJobSource
{
    public string Id => "work";

    private static readonly Dictionary<string, int> UkrMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["січня"] = 1, ["лютого"] = 2, ["березня"] = 3, ["квітня"] = 4,
        ["травня"] = 5, ["червня"] = 6, ["липня"] = 7, ["серпня"] = 8,
        ["вересня"] = 9, ["жовтня"] = 10, ["листопада"] = 11, ["грудня"] = 12
    };

    public async Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http)
    {
        var opts = profile.Work ?? new WorkOptions();

        string? encodedKeywords = null;
        if (!string.IsNullOrWhiteSpace(opts.Keywords))
            encodedKeywords = string.Join("+", opts.Keywords
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));

        // Path structure: /jobs[-region][-keywords]/ or /jobs-remote[-keywords]/
        var paths = new List<string>();
        if (profile.Remote)
            paths.Add("jobs-remote");
        else if (opts.Regions is { Length: > 0 })
        {
            paths.AddRange(opts.Regions.Select(r => "jobs-" + r));
            if (profile.AlsoRemote) paths.Add("jobs-remote");
        }
        else
        {
            paths.Add("jobs");
            if (profile.AlsoRemote) paths.Add("jobs-remote");
        }

        var result = new List<Vacancy>();
        var first = true;
        foreach (var basePath in paths)
        {
            // robots.txt asks for Crawl-delay: 2
            if (!first) await Task.Delay(TimeSpan.FromSeconds(2));
            first = false;

            var path = encodedKeywords != null ? $"{basePath}-{encodedKeywords}" : basePath;
            var url = $"https://www.work.ua/{path}/";
            if (profile.Reservation) url += "?deferment=1";

            var html = await http.GetStringAsync(url);
            var parsed = Parse(html, remoteFetch: basePath == "jobs-remote");
            // ?deferment=1 guarantees the tag; without it the list page doesn't say -> unknown (null).
            // A second ?deferment=1 request could tag it like DOU does, but work.ua is Cloudflare-blocked now.
            if (profile.Reservation) foreach (var v in parsed) v.Reservation = true;
            result.AddRange(parsed);
        }
        return result;
    }

    private List<Vacancy> Parse(string html, bool remoteFetch)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var result = new List<Vacancy>();

        var links = doc.DocumentNode.SelectNodes("//h2/a[contains(@href, '/jobs/')]");
        if (links == null) return result;
        foreach (var a in links)
        {
            var href = a.GetAttributeValue("href", "");
            var match = Regex.Match(href, @"^/(?:ru/)?jobs/(\d+)/");
            if (!match.Success) continue;

            var card = a.Ancestors("div").FirstOrDefault(d => d.GetAttributeValue("class", "").Contains("card"));

            string company = "", salary = "", location = "";
            if (card != null)
            {
                company = TextAfterIcon(card, "glyphicon-company");
                salary = TextAfterIcon(card, "glyphicon-hryvnia");
                // City follows the company block as a plain span ending with a comma
                var citySpan = card.SelectSingleNode(
                    ".//span[contains(@class,'glyphicon-company')]/ancestor::div[1]//span[substring(normalize-space(text()), string-length(normalize-space(text())))=',']");
                location = citySpan?.InnerText.Trim().TrimEnd(',') ?? "";
            }

            // Publication date lives in the link's title attr: "..., вакансія від 15 липня 2026"
            DateTimeOffset? published = null;
            var titleAttr = HtmlEntity.DeEntitize(a.GetAttributeValue("title", ""));
            var dateMatch = Regex.Match(titleAttr, @"від (\d{1,2}) (\S+) (\d{4})");
            if (dateMatch.Success && UkrMonths.TryGetValue(dateMatch.Groups[2].Value, out var month))
                published = new DateTimeOffset(
                    int.Parse(dateMatch.Groups[3].Value), month,
                    int.Parse(dateMatch.Groups[1].Value), 0, 0, 0, TimeSpan.FromHours(2));

            result.Add(new Vacancy
            {
                Source = Id,
                Url = "https://www.work.ua/jobs/" + match.Groups[1].Value + "/",
                Title = HtmlEntity.DeEntitize(a.InnerText).Trim(),
                Company = company, Salary = salary, Location = location,
                Published = published, RemoteFetch = remoteFetch
            });
        }
        return result;
    }

    private static string TextAfterIcon(HtmlNode card, string iconClass)
    {
        var node = card.SelectSingleNode(
            $".//span[contains(@class,'{iconClass}')]/following::span[contains(@class,'strong-600')][1]");
        return node == null ? "" : CleanText(node.InnerText);
    }

    private static string CleanText(string s) =>
        Regex.Replace(HtmlEntity.DeEntitize(s), @"[\s   ]+", " ").Trim();
}
