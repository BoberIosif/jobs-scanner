using System.Text;

namespace JobsScanner;

// Keys that decide whether two listings are the same job (see Db/PostingWriter matching).
public static class VacancyKeys
{
    // Exact key: lower-case letters and digits only. "Senior .NET Developer" -> "seniornetdeveloper"
    public static string Normalize(string s)
    {
        s = s.ToLowerInvariant().Replace("r&d", "rnd").Replace("&amp;", "");
        return new string(s.Where(char.IsLetterOrDigit).ToArray());
    }

    // Same role, different wording
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["engineer"] = "developer", ["programmer"] = "developer", ["dev"] = "developer",
        ["розробник"] = "developer", ["програміст"] = "developer", ["інженерпрограміст"] = "developer",
        ["разработчик"] = "developer", ["программист"] = "developer",
        ["sr"] = "senior", ["jr"] = "junior", ["mid"] = "middle"
    };

    // Words that say where or how, not what the job is
    private static readonly HashSet<string> Noise =
    [
        "remote", "remotely", "віддалено", "віддалена", "віддалений", "дистанційно", "дистанційна",
        "удаленно", "удаленная", "hybrid", "гібрид", "гібридно", "kyiv", "kiev", "київ", "ukraine", "україна",
        "fulltime", "вакансія", "робота"
    ];

    // Fuzzy key: words, with tech names kept readable, synonyms folded and noise dropped.
    // "Senior C#/.NET Engineer (Remote)" -> "senior csharp dotnet developer"
    public static string TitleWords(string title)
    {
        var s = title.ToLowerInvariant()
            .Replace("c#", " csharp ").Replace(".net", " dotnet ").Replace("c++", " cpp ")
            .Replace("full-time", "fulltime").Replace("full time", "fulltime")
            .Replace("інженер-програміст", "інженерпрограміст");
        var words = Words(s)
            .Select(w => Synonyms.GetValueOrDefault(w, w))
            .Where(w => !Noise.Contains(w));
        return string.Join(' ', words);
    }

    // Seniority words: "Молодший спеціаліст" and "Спеціаліст" are similar strings but different jobs
    private static readonly HashSet<string> Levels =
    [
        "trainee", "intern", "junior", "middle", "senior", "lead", "head", "principal", "staff", "chief",
        "стажер", "молодший", "старший", "провідний", "головний", "керівник", "junior+", "middle+"
    ];

    // For fuzzy matches: both titles (TitleWords form) name the same levels and the same numbers
    // ("Support Engineer (4745)" vs "(4747)" are two requisitions).
    public static bool SameLevelAndNumbers(string titleWordsA, string titleWordsB)
    {
        static (HashSet<string> Levels, HashSet<string> Numbers) Marks(string words)
        {
            var w = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return (w.Where(Levels.Contains).ToHashSet(), w.Where(x => x.All(char.IsDigit)).ToHashSet());
        }
        var (la, na) = Marks(titleWordsA);
        var (lb, nb) = Marks(titleWordsB);
        return la.SetEquals(lb) && na.SetEquals(nb);
    }

    private static readonly HashSet<string> LegalForms =
    [
        "тов", "тзов", "ооо", "фоп", "пп", "прат", "пат", "ат", "ват", "зат", "кп", "дп",
        "llc", "ltd", "inc", "gmbh", "corp", "corporation", "co", "sp", "zoo", "limited", "plc"
    ];

    // Company without legal form and punctuation: "ТОВ «Дрон»" and "Дрон LLC" -> "дрон"
    public static string CompanyKey(string company)
    {
        var words = Words(company.ToLowerInvariant()).ToList();
        var kept = words.Where(w => !LegalForms.Contains(w) && w.Length > 1).ToList();
        return string.Concat(kept.Count > 0 ? kept : words);
    }

    private static IEnumerable<string> Words(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); continue; }
            if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
