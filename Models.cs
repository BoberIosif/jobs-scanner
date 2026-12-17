using System.Text.Json.Serialization;
using JobsScanner.Db;

namespace JobsScanner;

public class AppConfig
{
    [JsonPropertyName("profiles")] public List<Profile> Profiles { get; set; } = [];

    public static AppConfig Load(string baseDir) =>
        System.Text.Json.JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(Path.Combine(baseDir, "profiles.json"))) ?? new AppConfig();
}

public class Profile
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("sources")] public string[] Sources { get; set; } = [];
    // false = profile is kept in config but skipped on every run
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("remote")] public bool Remote { get; set; }
    // With remote=false: additionally fetch remote-anywhere vacancies on top of the region-filtered ones
    [JsonPropertyName("alsoRemote")] public bool AlsoRemote { get; set; }
    // Allowed cities for NON-remote vacancies (exact per-segment match against location).
    // Remote vacancies and unknown locations always pass.
    [JsonPropertyName("cityWhitelist")] public string[]? CityWhitelist { get; set; }
    [JsonPropertyName("reservation")] public bool Reservation { get; set; }
    // false = scanned and cached for the UI, but not printed in console / the scheduled text report
    // (high-volume profiles that are browsed only in the UI)
    [JsonPropertyName("report")] public bool Report { get; set; } = true;
    // Tag ids (see tags.json) the UI hides by default for this profile; the user can toggle them back
    [JsonPropertyName("uiHiddenTags")] public string[]? UiHiddenTags { get; set; }
    // Which tags.json rules apply to this profile: absent/empty = no tagging, ["*"] = all, or a list of ids
    [JsonPropertyName("tags")] public string[]? Tags { get; set; }
    [JsonPropertyName("robota")] public RobotaOptions? Robota { get; set; }
    [JsonPropertyName("dou")] public DouOptions? Dou { get; set; }
    [JsonPropertyName("djinni")] public DjinniOptions? Djinni { get; set; }
    [JsonPropertyName("work")] public WorkOptions? Work { get; set; }
    // With remote=false: drop vacancies that are remote only (the simple form's "office" choice)
    [JsonPropertyName("officeOnly")] public bool OfficeOnly { get; set; }

    // From the DB (Db/ProfileStore), not part of the stored config
    [JsonIgnore] public long OwnerId { get; set; } = Accounts.OwnerId;
    [JsonIgnore] public string Rules { get; set; } = "";
    [JsonIgnore] public string GlobalRules { get; set; } = "";
    // The profile's user may use the AI (the owner, or a person the owner switched it on for)
    [JsonIgnore] public bool AiAllowed { get; set; } = true;
    // Verdicts per day for a user other than the owner; null = no limit
    [JsonIgnore] public int? AiDailyLimit { get; set; }
    [JsonIgnore] public bool Judged => Report && AiAllowed && Rules != "";
    [JsonIgnore] public string RulesVersion => FilterRules.Version(GlobalRules, Rules);
}

public class RobotaOptions
{
    [JsonPropertyName("keywords")] public string[]? Keywords { get; set; }
    [JsonPropertyName("itRubric")] public bool ItRubric { get; set; }
    [JsonPropertyName("noExperience")] public bool NoExperience { get; set; }
    // Oblast filter, e.g. "1" = Київська область. Applied only when remote=false.
    [JsonPropertyName("regionId")] public string? RegionId { get; set; }
    // Rubric ids, ONE query per rubric (each gets its own 40-item window), e.g. "11" = admin staff.
    // Query { rubrics { id name } } on https://dracula.rabota.ua/ lists them.
    [JsonPropertyName("rubricIds")] public string[]? RubricIds { get; set; }
    // Result pages (40 items each) per query; >1 for high-volume queries so nothing slips
    // between runs. Default 1.
    [JsonPropertyName("pages")] public int Pages { get; set; } = 1;
    // Extra standalone keyword queries run WITHOUT the rubric filter (same remote / region / pages),
    // for roles that live in rubrics the profile doesn't scan, e.g. ["Instagram", "інтернет-магазин"]
    [JsonPropertyName("keywordQueries")] public string[]? KeywordQueries { get; set; }
}

public class DouOptions
{
    [JsonPropertyName("categories")] public string[]? Categories { get; set; }
    [JsonPropertyName("beginnersOnly")] public bool BeginnersOnly { get; set; }
    // Extra full-text search terms, combined with "бронювання" when reservation is on
    [JsonPropertyName("search")] public string? Search { get; set; }
    // Several independent searches, one RSS request each (combined with every category).
    // Use instead of `search` when one phrase can't cover the role, e.g. ["пайщик", "збиральник"].
    [JsonPropertyName("searches")] public string[]? Searches { get; set; }
}

public class DjinniOptions
{
    [JsonPropertyName("primaryKeywords")] public string[]? PrimaryKeywords { get; set; }
    [JsonPropertyName("expLevels")] public string[]? ExpLevels { get; set; }
    // Keep only items whose title or description has one of these words (for roles that have no
    // Djinni category: the whole feed is fetched and filtered here)
    [JsonPropertyName("textFilter")] public string[]? TextFilter { get; set; }
}

public class WorkOptions
{
    // Plain words, e.g. "c# .net" — they get URL-encoded and joined with '+'
    [JsonPropertyName("keywords")] public string? Keywords { get; set; }
    // City slugs, e.g. ["kyiv", "brovary"] — work.ua has no oblast filter, only city pages.
    // Applied only when remote=false; each slug is a separate request (2s crawl-delay).
    [JsonPropertyName("regions")] public string[]? Regions { get; set; }
}

// One listing as a source returns it (stored as a posting, see Db/PostingWriter)
public class Vacancy
{
    public required string Source { get; init; }
    public required string Url { get; init; }
    public required string Title { get; init; }
    public string Company { get; init; } = "";
    public string Location { get; init; } = "";
    public string Salary { get; init; } = "";
    public DateTimeOffset? Published { get; init; }
    // True when this vacancy came from a remote-filtered query/page
    public bool RemoteFetch { get; init; }
    // "Бронювання" tag: true = the employer offers it, false = checked and it doesn't,
    // null = the source can't tell (work.ua while blocked). Set by each source.
    public bool? Reservation { get; set; }
    // Plain-text description when the source provides one (tags, change detection, AI snippet)
    public string Text { get; set; } = "";
    // Site categories (robota.ua rubrics, short names), shown and filterable in the UI
    public List<string> Rubrics { get; set; } = [];
    // Tag ids from tags.json, assigned by Tagger after fetching
    public List<string> Tags { get; set; } = [];
}
