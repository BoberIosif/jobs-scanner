using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace JobsScanner;

// One tag rule from tags.json. Regexes are case-insensitive .NET syntax.
public class TagRule
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    // bad / good / info — only affects the chip colour in the UI
    [JsonPropertyName("kind")] public string Kind { get; set; } = "info";
    // Matched against the title only
    [JsonPropertyName("title")] public string[] Title { get; set; } = [];
    // Matched against title + full description
    [JsonPropertyName("text")] public string[] Text { get; set; } = [];
    // Also tag when the title or the description is mostly Latin script (an English-language posting)
    [JsonPropertyName("latin")] public bool Latin { get; set; }
}

// Assigns tag ids to vacancies from the rules in tags.json (next to profiles.json).
// A missing tags.json simply means no tags.
public class Tagger
{
    private class FileShape { [JsonPropertyName("tags")] public List<TagRule> Tags { get; set; } = []; }

    private readonly List<(TagRule Rule, Regex[] Title, Regex[] Text)> _rules = [];

    public IReadOnlyList<TagRule> Rules => _rules.Select(r => r.Rule).ToList();

    public static Tagger Load(string path)
    {
        var tagger = new Tagger();
        if (!File.Exists(path)) return tagger;
        var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)) ?? new FileShape();
        foreach (var rule in shape.Tags)
        {
            Regex Compile(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            tagger._rules.Add((rule, rule.Title.Select(Compile).ToArray(), rule.Text.Select(Compile).ToArray()));
        }
        return tagger;
    }

    public List<string> Tag(Vacancy v)
    {
        var all = v.Title + "\n" + v.Text;
        var result = new List<string>();
        foreach (var (rule, title, text) in _rules)
        {
            var hit = title.Any(r => SafeMatch(r, v.Title))
                      || text.Any(r => SafeMatch(r, all))
                      || (rule.Latin && (IsMostlyLatin(v.Title, minLetters: 6, share: 0.6) ||
                                         IsMostlyLatin(v.Text, minLetters: 200, share: 0.5)));
            if (hit) result.Add(rule.Id);
        }
        return result;
    }

    private static bool SafeMatch(Regex r, string s)
    {
        try { return r.IsMatch(s); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    // Share of Latin letters among all letters (Latin + Cyrillic). Short strings don't count.
    private static bool IsMostlyLatin(string s, int minLetters, double share)
    {
        int latin = 0, cyr = 0;
        foreach (var c in s)
        {
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') latin++;
            else if (c is >= 'Ѐ' and <= 'ӿ') cyr++;
        }
        var letters = latin + cyr;
        return letters >= minLetters && latin >= share * letters;
    }
}
