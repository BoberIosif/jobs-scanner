using Dapper;

namespace JobsScanner.Db;

// The user's hand edits from the UI: marks, and fixing wrong matches (merge two vacancies into one,
// split a listing off into its own vacancy).
public sealed class Curation(VacancyDb db)
{
    public static readonly string[] Statuses = ["applied", "hidden", "star"];

    // One user's mark; status == null clears it; false when there is no such vacancy
    public async Task<bool> SetStatusAsync(long userId, long vacancyId, string? status, string? note, DateTime now)
    {
        if (status != null && !Statuses.Contains(status)) throw new ArgumentException($"unknown status '{status}'");
        await using var conn = await db.OpenAsync();
        if (!await conn.ExecuteScalarAsync<bool>("select exists (select 1 from vacancies where id = @vacancyId)", new { vacancyId }))
            return false;
        await conn.ExecuteAsync(status == null
            ? "delete from user_marks where user_id = @userId and vacancy_id = @vacancyId"
            : """
              insert into user_marks (user_id, vacancy_id, status, status_at, note)
              values (@userId, @vacancyId, @status, @now, @note)
              on conflict (user_id, vacancy_id) do update set
                  status = excluded.status, status_at = excluded.status_at, note = excluded.note
              """, new { userId, vacancyId, status, note, now });
        return true;
    }

    // Moves every listing of `fromId` into `intoId` and deletes `fromId`. The target keeps its own marks (of
    // each user) and verdicts; where it has none, it takes those of the merged vacancy.
    public async Task MergeAsync(long fromId, long intoId)
    {
        if (fromId == intoId) throw new ArgumentException("cannot merge a vacancy into itself");
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var found = await conn.ExecuteScalarAsync<int>("select count(*) from vacancies where id in (@fromId, @intoId)", new { fromId, intoId }, tx);
        if (found != 2) throw new KeyNotFoundException("no such vacancy");

        await conn.ExecuteAsync("""
            update vacancies t set
                first_seen = least(t.first_seen, f.first_seen), last_seen = greatest(t.last_seen, f.last_seen),
                company = case when t.company_key = '' then f.company else t.company end,
                company_key = case when t.company_key = '' then f.company_key else t.company_key end
            from vacancies f where t.id = @intoId and f.id = @fromId
            """, new { fromId, intoId }, tx);
        await conn.ExecuteAsync("""
            insert into vacancy_verdicts (vacancy_id, profile_id, verdict, priority, reason, method, model, rules_version, judged_at)
            select @intoId, profile_id, verdict, priority, reason, method, model, rules_version, judged_at
            from vacancy_verdicts where vacancy_id = @fromId
            on conflict (vacancy_id, profile_id) do nothing
            """, new { fromId, intoId }, tx);
        await conn.ExecuteAsync("""
            insert into user_marks (user_id, vacancy_id, status, status_at, note)
            select user_id, @intoId, status, status_at, note from user_marks where vacancy_id = @fromId
            on conflict (user_id, vacancy_id) do nothing
            """, new { fromId, intoId }, tx);
        await conn.ExecuteAsync("update vacancy_reports set vacancy_id = @intoId where vacancy_id = @fromId", new { fromId, intoId }, tx);
        await conn.ExecuteAsync(
            "update postings set vacancy_id = @intoId, match_method = 'manual', match_score = null where vacancy_id = @fromId",
            new { fromId, intoId }, tx);
        await conn.ExecuteAsync("delete from vacancies where id = @fromId", new { fromId }, tx);
        await tx.CommitAsync();
    }

    // Gives one listing its own new vacancy (no mark, no verdict: it goes to the model again).
    // Returns the new vacancy id. Splitting the only listing of a vacancy changes nothing.
    public async Task<long> SplitAsync(long postingId)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var p = await conn.QuerySingleOrDefaultAsync<(long VacancyId, string Title, string Company, DateTime FirstSeen, DateTime LastSeen)>(
            "select vacancy_id, title, company, first_seen, last_seen from postings where id = @postingId", new { postingId }, tx);
        if (p == default) throw new KeyNotFoundException("no such listing");
        var siblings = await conn.ExecuteScalarAsync<int>("select count(*) from postings where vacancy_id = @VacancyId", new { p.VacancyId }, tx);
        if (siblings < 2) return p.VacancyId;

        var newId = await conn.ExecuteScalarAsync<long>("""
            insert into vacancies (title, company, title_norm, title_words, company_key, first_seen, last_seen)
            values (@Title, @Company, @TitleNorm, @TitleWords, @CompanyKey, @FirstSeen, @LastSeen)
            returning id
            """, new
        {
            p.Title, p.Company, TitleNorm = VacancyKeys.Normalize(p.Title), TitleWords = VacancyKeys.TitleWords(p.Title),
            CompanyKey = VacancyKeys.CompanyKey(p.Company), p.FirstSeen, p.LastSeen
        }, tx);
        await conn.ExecuteAsync(
            "update postings set vacancy_id = @newId, match_method = 'manual', match_score = null where id = @postingId",
            new { newId, postingId }, tx);
        await tx.CommitAsync();
        return newId;
    }
}
