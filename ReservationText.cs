using System.Net;
using System.Text.RegularExpressions;

namespace JobsScanner;

// Detects a military-reservation offer ("бронювання працівників") in free vacancy text.
// Used on full descriptions from every source on top of the structured flags (robota badge,
// DOU "бронювання" search), because many employers only mention it in the text.
public static partial class ReservationText
{
    // Every way the offer is usually written: UA, RU, EN. Matched on HTML-stripped, decoded text.
    //   бронювання / бронюванням / бронюємо / бронює, бронь / броню / броні, заброньовані / забронюємо,
    //   бронирование / бронируем, "reservation from mobilization", "military deferment", "mobilization exemption"
    [GeneratedRegex(
        // No bare "бронь\w*": it would match "броньований" (armored), common in defense vacancies
        @"бронюв\w*|бронює\w*|\bбронь\b|\bброн[юі]\b|заброн\w*|бронир\w*" +
        @"|reservation\s+(?:from|of|for)\s+(?:mobili[sz]ation|military|conscription|employees|staff)" +
        @"|(?:military|mobili[sz]ation)\s+(?:reservation|deferment|exemption)|deferment\s+from\s+(?:mobili[sz]ation|military)",
        RegexOptions.IgnoreCase)]
    private static partial Regex MentionRegex();

    // "Бронювання готелів / квитків / столиків" — booking, not military reservation
    [GeneratedRegex(
        @"^\S*\W+(?:\S+\W+)?(готел|хостел|апартамент|жит(?:ла|ло)|квит|білет|тур[іиа]|подорож|авіа|столик|ресторан|номер|заклад|поїзд|переліт|booking|hotel|ticket|flight|travel)",
        RegexOptions.IgnoreCase)]
    private static partial Regex BookingAfterRegex();

    // Negations right before: "не надаємо бронювання", "без бронювання", "немає броні"
    [GeneratedRegex(@"(?:не\s+(?:надає\w*|надаєм\w*|переда\w*|можлив\w*|передбач\w*)|немає|нема|відсутн\w*|без|no|without)\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex NegatedBeforeRegex();

    // Negations right after: "бронювання не надається / не передбачене / відсутнє / немає"
    [GeneratedRegex(@"^\S*\s+(?:не\s+(?:надає\w*|передбач\w*|можлив\w*|здійсню\w*)|відсутн\w*|немає|нема|not\s+(?:provided|available|offered))",
        RegexOptions.IgnoreCase)]
    private static partial Regex NegatedAfterRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    // Strips HTML (works on already-escaped RSS content too) and collapses whitespace
    public static string Plain(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var s = WebUtility.HtmlDecode(WebUtility.HtmlDecode(html)); // RSS often double-encodes
        s = TagRegex().Replace(s, " ");
        return Regex.Replace(s.Replace(' ', ' '), @"\s+", " ");
    }

    public static bool Mentions(string? text)
    {
        var s = Plain(text);
        foreach (Match m in MentionRegex().Matches(s))
        {
            var after = s.Substring(m.Index, Math.Min(m.Length + 60, s.Length - m.Index));
            var before = s[Math.Max(0, m.Index - 35)..m.Index];
            if (BookingAfterRegex().IsMatch(after)) continue;
            if (NegatedBeforeRegex().IsMatch(before)) continue;
            if (NegatedAfterRegex().IsMatch(after)) continue;
            return true;
        }
        return false;
    }
}
