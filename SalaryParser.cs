using System.Globalization;
using System.Text.RegularExpressions;

namespace JobsScanner;

// Min/Max are in the vacancy's own currency, per month as published. Either bound may be null:
// "від $6000" -> (6000, null), "до $5000" -> (null, 5000), "$1500–2500" -> (1500, 2500),
// a single figure "35 000 грн" -> (35000, 35000).
public record SalaryInfo(decimal? Min, decimal? Max, string Currency);

// One parser for every source's free-text salary:
//   DOU     "$1500–2500", "від $6000", "до $5000"
//   robota  "50,000–70,000 грн", "від 30 000 грн", "35 000 грн"
//   work.ua "30 000 – 40 000 грн", "25 000 грн"
// Returns null when the text carries no recognizable currency + number ("якщо нема то нема").
public static partial class SalaryParser
{
    [GeneratedRegex(@"(\d[\d\s.,]*\d|\d)\s*([kк])?", RegexOptions.IgnoreCase)]
    private static partial Regex NumberRegex();

    // Normalizes the many space look-alikes (incl. a literal "&nbsp;" DOU leaves in RSS titles)
    public static string Clean(string s) => s
        .Replace("&nbsp;", " ").Replace(' ', ' ').Replace(' ', ' ').Replace(' ', ' ')
        .Trim();

    public static SalaryInfo? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = Clean(text).ToLowerInvariant();

        string? currency =
            s.Contains('$') || s.Contains("usd") ? "USD" :
            s.Contains('€') || s.Contains("eur") ? "EUR" :
            s.Contains("грн") || s.Contains("uah") || s.Contains('₴') ? "UAH" : null;
        if (currency == null) return null;

        var numbers = NumberRegex().Matches(s)
            .Select(m => ParseNumber(m.Groups[1].Value, thousands: m.Groups[2].Success))
            .Where(n => n > 0)
            .ToList();
        if (numbers.Count == 0) return null;

        if (numbers.Count >= 2)
            return new SalaryInfo(Math.Min(numbers[0], numbers[1]), Math.Max(numbers[0], numbers[1]), currency);

        var n = numbers[0];
        if (Regex.IsMatch(s, @"(^|\s)(до|up to)\s")) return new SalaryInfo(null, n, currency);
        if (Regex.IsMatch(s, @"(^|\s)(від|от|from)\s")) return new SalaryInfo(n, null, currency);
        return new SalaryInfo(n, n, currency);
    }

    // "50,000" / "50 000" / "50.000" are all thousands separators here — salaries are whole numbers
    private static decimal ParseNumber(string raw, bool thousands)
    {
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (!decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return 0;
        return thousands ? n * 1000 : n;
    }
}
