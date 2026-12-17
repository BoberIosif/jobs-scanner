using Dapper;

namespace JobsScanner.Db;

public sealed class ReportRow
{
    public long Id { get; init; }
    public long VacancyId { get; init; }
    public string ProfileId { get; init; } = "";
    public string Login { get; init; } = "";
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public string Url { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Note { get; init; } = "";
    public DateTime CreatedAt { get; init; }
}

// Complaints about vacancies. "irrelevant" only hides the vacancy for the person; the rest go to the owner.
public sealed class VacancyReports(VacancyDb db)
{
    public const int PerDay = 30;

    // In the order the UI lists them
    public static readonly (string Id, string Label)[] Reasons =
    [
        ("duplicate", "Дублікат"), ("irrelevant", "Нерелевантна"), ("scam", "Шахрайство"),
        ("closed", "Закрита"), ("wrong_data", "Неправильні дані"), ("other", "Інше")
    ];

    // Null = saved, otherwise what is wrong
    public async Task<string?> AddAsync(long userId, long vacancyId, string profileId, string reason, string note, DateTime now)
    {
        if (Reasons.All(r => r.Id != reason)) return "Невідома причина.";
        if (note.Length > 500) return "Коментар задовгий.";
        if (reason == "other" && note == "") return "Опиши, що не так.";
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select 1 from users where id = @userId for update", new { userId }, tx);
        if (!await conn.ExecuteScalarAsync<bool>("""
                select exists (select 1 from posting_profiles pp join postings p on p.id = pp.posting_id
                               where pp.profile_id = @profileId and p.vacancy_id = @vacancyId)
                """, new { profileId, vacancyId }, tx))
            return "Такої вакансії немає.";
        if (await conn.ExecuteScalarAsync<int>("select count(*) from vacancy_reports where user_id = @userId and created_at > @since",
                new { userId, since = now.AddDays(-1) }, tx) >= PerDay)
            return "Забагато скарг за день.";
        // The same complaint twice is one complaint
        await conn.ExecuteAsync("""
            insert into vacancy_reports (user_id, vacancy_id, profile_id, reason, note, created_at, resolved_at)
            select @userId, @vacancyId, @profileId, @reason, @note, @now, case when @reason = 'irrelevant' then @now end
            where not exists (select 1 from vacancy_reports
                              where user_id = @userId and vacancy_id = @vacancyId and reason = @reason and resolved_at is null)
            """, new { userId, vacancyId, profileId, reason, note, now }, tx);
        if (reason == "irrelevant")
            await conn.ExecuteAsync("""
                insert into user_marks (user_id, vacancy_id, status, status_at) values (@userId, @vacancyId, 'hidden', @now)
                on conflict (user_id, vacancy_id) do nothing
                """, new { userId, vacancyId, now }, tx);
        await tx.CommitAsync();
        return null;
    }

    public async Task<List<ReportRow>> OpenAsync()
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<ReportRow>("""
            select r.id, r.vacancy_id, r.profile_id, u.login, v.title, v.company, r.reason, r.note, r.created_at,
                   coalesce((select url from postings p where p.vacancy_id = v.id order by p.last_seen desc limit 1), '') as url
            from vacancy_reports r join users u on u.id = r.user_id join vacancies v on v.id = r.vacancy_id
            where r.resolved_at is null order by r.created_at
            """)).ToList();
    }

    public async Task<bool> ResolveAsync(long id, DateTime now)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteAsync("update vacancy_reports set resolved_at = @now where id = @id and resolved_at is null", new { id, now }) == 1;
    }
}
