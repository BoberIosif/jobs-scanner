using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace JobsScanner.Sources;

// robota.ua's own SPA GraphQL endpoint (open, anonymous): https://dracula.rabota.ua/
// The only source with a REAL structured reservation filter: isReservation: true.
// scheduleIds: "3" = remote. Rubric id "1" = IT.
public class RobotaSource : IJobSource
{
    public string Id => "robota";

    private const string Query = """
        query($filter: PublishedVacanciesFilterInput!, $page: Int!) {
          publishedVacancies(filter: $filter, pagination: {page: $page, count: 40}, sort: BY_DATE) {
            totalCount
            items {
              id title
              company { id name }
              city { name }
              salary { amount amountFrom amountTo }
              firstPublishedAt
              badges { name }
              fullDescription
              subrubrics { rubric { name } }
            }
          }
        }
        """;

    public async Task<List<Vacancy>> FetchAsync(Profile profile, HttpClient http)
    {
        var opts = profile.Robota ?? new RobotaOptions();
        string?[] keywordSets = opts.Keywords is { Length: > 0 } ? opts.Keywords : new string?[] { null };
        // rubricIds: one query per rubric; otherwise the single legacy itRubric switch (or no rubric)
        string?[] rubricSets = opts.RubricIds is { Length: > 0 } ? opts.RubricIds
            : opts.ItRubric ? new string?[] { "1" } : new string?[] { null };
        var pages = Math.Clamp(opts.Pages, 1, 10);
        var result = new List<Vacancy>();

        // (keyword, rubric) pairs: the main keyword x rubric grid, plus standalone keyword queries
        var queries = keywordSets.SelectMany(k => rubricSets.Select(r => (Keyword: k, Rubric: r)))
            .Concat((opts.KeywordQueries ?? []).Select(k => (Keyword: (string?)k, Rubric: (string?)null)))
            .Distinct();

        foreach (var (keyword, rubric) in queries)
        {
            // Region-filtered variant, plus an optional remote-anywhere variant on top
            var variants = new List<(JsonObject Filter, bool Remote)>
            {
                (BuildFilter(profile, opts, keyword, rubric, remoteVariant: false), profile.Remote)
            };
            if (!profile.Remote && profile.AlsoRemote)
                variants.Add((BuildFilter(profile, opts, keyword, rubric, remoteVariant: true), true));

            foreach (var (filter, remote) in variants)
            for (var page = 0; page < pages; page++)
            {
                var items = await RunQuery(filter, page, http, remote);
                result.AddRange(items);
                if (items.Count < 40) break; // last page
            }
        }
        return result;
    }

    private static JsonObject BuildFilter(Profile profile, RobotaOptions opts, string? keyword, string? rubric, bool remoteVariant)
    {
        var filter = new JsonObject();
        if (keyword != null) filter["keywords"] = keyword;
        if (profile.Remote || remoteVariant) filter["scheduleIds"] = new JsonArray("3");
        else if (opts.RegionId != null) filter["regionId"] = opts.RegionId;
        if (profile.Reservation) filter["isReservation"] = true;
        if (opts.NoExperience) filter["showOnlyWithoutExperience"] = true;
        if (rubric != null)
            filter["rubrics"] = new JsonArray(new JsonObject
            {
                ["id"] = rubric, ["subrubricIds"] = new JsonArray()
            });
        return filter;
    }

    private async Task<List<Vacancy>> RunQuery(JsonObject filter, int page, HttpClient http, bool remoteFetch)
    {
        var result = new List<Vacancy>();
        {
            var body = new JsonObject
            {
                ["query"] = Query,
                ["variables"] = new JsonObject { ["filter"] = filter.DeepClone(), ["page"] = page }
            };

            using var response = await http.PostAsync("https://dracula.rabota.ua/",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync());

            if (json?["errors"] is JsonArray errors && errors.Count > 0)
                throw new InvalidOperationException("GraphQL error: " + errors[0]?["message"]);

            foreach (var item in json?["data"]?["publishedVacancies"]?["items"] as JsonArray ?? [])
            {
                if (item == null) continue;
                var id = item["id"]?.GetValue<string>() ?? "";
                var companyId = item["company"]?["id"]?.GetValue<string>();

                DateTimeOffset? published = null;
                if (DateTimeOffset.TryParse(item["firstPublishedAt"]?.GetValue<string>(), out var d))
                    published = d;

                result.Add(new Vacancy
                {
                    Source = Id,
                    Url = companyId != null
                        ? $"https://robota.ua/company{companyId}/vacancy{id}"
                        : $"https://robota.ua/vacancy{id}",
                    Title = item["title"]?.GetValue<string>() ?? "",
                    Company = item["company"]?["name"]?.GetValue<string>()?.Trim() ?? "",
                    Location = item["city"]?["name"]?.GetValue<string>() ?? "",
                    Salary = FormatSalary(item["salary"]),
                    Published = published,
                    RemoteFetch = remoteFetch,
                    Text = ReservationText.Plain(item["fullDescription"]?.GetValue<string>()),
                    // "Адміністративний персонал - Водії - Кур'єри" -> "Адміністративний персонал"
                    Rubrics = (item["subrubrics"] as JsonArray ?? [])
                        .Select(sr => sr?["rubric"]?["name"]?.GetValue<string>()?.Split(" - ")[0].Trim())
                        .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!).Distinct().ToList(),
                    // The "Бронирование сотрудников" badge is exactly what isReservation filters on,
                    // but many employers only write it in the text — check the full description too
                    Reservation = (item["badges"] as JsonArray ?? []).Any(b =>
                        b?["name"]?.GetValue<string>() is { } n &&
                        (n.Contains("Бронир", StringComparison.OrdinalIgnoreCase) ||
                         n.Contains("Бронюв", StringComparison.OrdinalIgnoreCase)))
                        || ReservationText.Mentions(item["fullDescription"]?.GetValue<string>())
                        || ReservationText.Mentions(item["title"]?.GetValue<string>())
                });
            }
        }
        return result;
    }

    private static string FormatSalary(JsonNode? salary)
    {
        if (salary == null) return "";
        long amount = salary["amount"]?.GetValue<long>() ?? 0;
        long from = salary["amountFrom"]?.GetValue<long>() ?? 0;
        long to = salary["amountTo"]?.GetValue<long>() ?? 0;
        if (from > 0 && to > 0) return $"{from:N0}–{to:N0} грн";
        if (amount > 0) return $"{amount:N0} грн";
        if (from > 0) return $"від {from:N0} грн";
        if (to > 0) return $"до {to:N0} грн";
        return "";
    }
}
