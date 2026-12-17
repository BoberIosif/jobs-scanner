using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace JobsScanner;

// The simple profile form: a few plain fields, translated into the settings of each site.
// Djinni answers with ALL its jobs for a category it doesn't know, so only categories that are known to
// work (README.md) are listed; everything else searches by words.
public sealed class ProfileForm
{
    [JsonPropertyName("direction")] public string Direction { get; set; } = "other";
    [JsonPropertyName("keywords")] public string[] Keywords { get; set; } = [];
    // remote | city | both
    [JsonPropertyName("where")] public string Where { get; set; } = "remote";
    [JsonPropertyName("cities")] public string[] Cities { get; set; } = [];
    [JsonPropertyName("noExperience")] public bool NoExperience { get; set; }
    [JsonPropertyName("reservation")] public bool Reservation { get; set; }
    [JsonPropertyName("sources")] public string[] Sources { get; set; } = [];

    public sealed record DirectionDef(string Id, string Label, bool It, string[] Words, string? Dou = null, string? Djinni = null);

    public static readonly DirectionDef[] Directions =
    [
        new("dotnet", "C# / .NET", true, [".NET", "C#"], ".NET", ".NET"),
        new("cpp", "C / C++", true, ["C++"], "C++", "C++"),
        new("embedded", "Embedded", true, ["Embedded"], "Embedded", "Embedded"),
        new("ai", "AI / LLM", true, ["AI", "LLM"], null, "ML AI"),
        new("it", "Інше в IT (за словами)", true, []),
        new("support", "Підтримка клієнтів", false, ["підтримка клієнтів"], "Support", "Support"),
        new("hr", "HR / рекрутинг", false, ["рекрутер", "HR"], "HR", "HR"),
        new("finance", "Фінанси", false, ["фінансист"], "Finance", "Finances"),
        new("pm", "Project Manager", false, ["Project Manager"], "Project Manager", "Project Manager"),
        new("office", "Офіс-менеджер", false, ["офіс-менеджер"], "Office Manager"),
        new("assistant", "Асистент", false, ["асистент"], "Assistant"),
        new("other", "Будь-що інше (за словами)", false, []),
    ];

    // Cities that robota.ua's Kyiv oblast filter (regionId 1) covers
    private static readonly string[] KyivOblast =
        ["Київ", "Ірпінь", "Буча", "Гостомель", "Ворзель", "Коцюбинське", "Бровари", "Вишневе", "Бориспіль", "Вишгород", "Боярка", "Обухів", "Біла Церква", "Фастів"];

    public const int MaxKeywords = 5;
    public const int MaxCities = 10;

    // Tidies the fields up; returns what is wrong with them, in Ukrainian
    public List<string> Normalize()
    {
        Keywords = Clean(Keywords);
        Cities = Clean(Cities);
        Sources = (Sources ?? []).Distinct().ToArray();
        var errors = new List<string>();
        var dir = Directions.FirstOrDefault(d => d.Id == Direction);
        if (dir == null) return ["Невідомий напрям."];
        if (Keywords.Length == 0 && dir.Words.Length == 0) errors.Add("Додай хоча б одне слово для пошуку.");
        if (Keywords.Length > MaxKeywords) errors.Add($"Слів для пошуку може бути не більше {MaxKeywords}.");
        if (Keywords.Any(k => k.Length is < 2 or > 40)) errors.Add("Слово для пошуку: від 2 до 40 символів.");
        if (Where is not ("remote" or "city" or "both")) errors.Add("Обери, де шукати.");
        if (Where != "remote" && Cities.Length == 0) errors.Add("Вкажи хоча б одне місто.");
        if (Cities.Length > MaxCities) errors.Add($"Міст може бути не більше {MaxCities}.");
        if (Cities.Any(c => c.Length > 40)) errors.Add("Назва міста задовга.");
        if (Sources.Length == 0 || Sources.Any(s => s is not ("robota" or "dou" or "djinni"))) errors.Add("Обери хоча б один сайт.");
        else if (!SourcesFor(dir).Any()) errors.Add("На Djinni немає такого напряму: додай ще один сайт.");
        return errors;
    }

    private static string[] Clean(string[]? values) =>
        (values ?? []).Select(v => Regex.Replace(v ?? "", @"[\p{Cc}\s]+", " ").Trim()).Where(v => v != "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Djinni is an IT site: other fields only when it has a category for them
    private IEnumerable<string> SourcesFor(DirectionDef dir) => Sources.Where(s => s != "djinni" || dir.It || dir.Djinni != null);

    // Call after Normalize() returned no errors. With a category and no words of the user's own the category
    // is the search; with words, they narrow it.
    public Profile Build()
    {
        var dir = Directions.First(d => d.Id == Direction);
        var words = Keywords.Length > 0 ? Keywords : dir.Words;
        var p = new Profile
        {
            Sources = SourcesFor(dir).ToArray(),
            Remote = Where == "remote", AlsoRemote = Where == "both", OfficeOnly = Where == "city",
            CityWhitelist = Where == "remote" ? null : Cities,
            Reservation = Reservation,
            Report = true
        };
        if (p.Sources.Contains("robota"))
            p.Robota = new RobotaOptions
            {
                Keywords = words, ItRubric = dir.It, NoExperience = NoExperience,
                RegionId = Where != "remote" && Cities.All(c => KyivOblast.Contains(c, StringComparer.OrdinalIgnoreCase)) ? "1" : null
            };
        if (p.Sources.Contains("dou"))
            p.Dou = new DouOptions
            {
                Categories = dir.Dou != null ? [dir.Dou] : null,
                Searches = dir.Dou != null && Keywords.Length == 0 ? null : words,
                BeginnersOnly = NoExperience
            };
        if (p.Sources.Contains("djinni"))
            p.Djinni = new DjinniOptions
            {
                PrimaryKeywords = dir.Djinni != null ? [dir.Djinni] : null,
                TextFilter = Keywords.Length > 0 || dir.Djinni == null ? words : null,
                ExpLevels = NoExperience ? ["no_exp", "1y"] : null
            };
        return p;
    }
}

// Limits for settings typed by users (the advanced mode takes the raw config)
public static class ProfileLimits
{
    public const int MaxRequests = 25; // per scan, for users other than the owner
    public const int MaxRulesLength = 4000;
    public const int MaxTitleLength = 100;

    // Requests one scan of the profile makes to the sites, at most
    public static int Requests(Profile p)
    {
        static int N(string[]? a) => a is { Length: > 0 } ? a.Length : 1;
        var total = 0;
        foreach (var s in p.Sources.Distinct())
            total += s switch
            {
                "robota" => (N(p.Robota?.Keywords) * N(p.Robota?.RubricIds) + (p.Robota?.KeywordQueries?.Length ?? 0))
                            * (!p.Remote && p.AlsoRemote ? 2 : 1) * Math.Clamp(p.Robota?.Pages ?? 1, 1, 10),
                "dou" => N(p.Dou?.Categories) * N(p.Dou?.Searches) * (p.Reservation ? 1 : 2),
                "djinni" => N(p.Djinni?.PrimaryKeywords),
                "work" => p.Remote ? 1 : N(p.Work?.Regions) + (p.AlsoRemote ? 1 : 0),
                _ => 0
            };
        return total;
    }

    public static List<string> Validate(Profile p, bool isOwner)
    {
        if (p.Sources is not { Length: > 0 }) return ["Обери хоча б один сайт."];
        var errors = new List<string>();
        if (p.Sources.Any(s => s is not ("robota" or "dou" or "djinni" or "work"))) errors.Add("Невідомий сайт у sources.");
        // Region slugs go into the URL path as they are
        if (p.Work?.Regions?.Any(r => !Regex.IsMatch(r ?? "", "^[a-z-]{2,30}$")) == true) errors.Add("work.regions: лише латинські літери й дефіс.");

        string[]?[] lists = [p.CityWhitelist, p.UiHiddenTags, p.Tags, p.Robota?.Keywords, p.Robota?.RubricIds, p.Robota?.KeywordQueries,
            p.Dou?.Categories, p.Dou?.Searches, p.Djinni?.PrimaryKeywords, p.Djinni?.ExpLevels, p.Djinni?.TextFilter, p.Work?.Regions];
        string?[] singles = [p.Robota?.RegionId, p.Dou?.Search, p.Work?.Keywords];
        if (lists.Any(l => l != null && (l.Length > 30 || l.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 60)))
            || singles.Any(x => x?.Length > 100))
            errors.Add("Забагато значень у налаштуваннях або якесь із них порожнє чи задовге.");
        else if (errors.Count == 0 && !isOwner && Requests(p) > MaxRequests)
            errors.Add($"Забагато запитів до сайтів: {Requests(p)}, дозволено {MaxRequests}. Прибери частину слів або сайтів.");
        return errors;
    }
}
