using System.Security.Cryptography;
using System.Text;

namespace JobsScanner;

// Relevance rules as a file (filter-rules.md): only the seed for the DB, where rules live with each profile
// since 002_users_profiles.sql (edited in the UI). Markdown sections:
//   ## global        applies to every profile
//   ## <profile id>  rules for that profile
// Text before the first section is a comment for humans. A profile without a section is never judged.
// Version = hash of global + the profile's section: editing one profile's rules re-judges only that profile.
public sealed class FilterRules
{
    public const string FileName = "filter-rules.md";

    public string Global { get; }
    public IReadOnlyDictionary<string, string> Profiles { get; }

    private FilterRules(string global, Dictionary<string, string> profiles)
    {
        Global = global;
        Profiles = profiles;
    }

    public static FilterRules Load(string baseDir)
    {
        var path = Path.Combine(baseDir, FileName);
        return Parse(File.Exists(path) ? File.ReadAllText(path) : "");
    }

    public static FilterRules Parse(string markdown)
    {
        var sections = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        StringBuilder? current = null;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("## "))
            {
                var name = raw[3..].Trim();
                current = sections[name] = new StringBuilder();
                continue;
            }
            // '\n', not AppendLine: the version hash must be the same on Windows and Linux
            current?.Append(raw).Append('\n');
        }
        var texts = sections.ToDictionary(kv => kv.Key, kv => kv.Value.ToString().Trim());
        var global = texts.GetValueOrDefault("global", "");
        texts.Remove("global");
        return new FilterRules(global, texts.Where(kv => kv.Value != "").ToDictionary());
    }

    public bool Has(string profileId) => Profiles.ContainsKey(profileId);

    public string VersionOf(string profileId) => Version(Global, Profiles[profileId]);

    public static string Version(string global, string rules) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(global + "\n---\n" + rules)))[..12];
}
