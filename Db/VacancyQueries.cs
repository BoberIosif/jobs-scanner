using Dapper;

namespace JobsScanner.Db;

public sealed class PostingView
{
    public long Id { get; init; }
    public long VacancyId { get; init; }
    public string Source { get; init; } = "";
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public string Location { get; init; } = "";
    public string Salary { get; init; } = "";
    public decimal? SalaryMin { get; init; }
    public decimal? SalaryMax { get; init; }
    public string? SalaryCurrency { get; init; }
    public DateTime? Published { get; init; }
    public bool? Reservation { get; init; }
    public string[] Rubrics { get; init; } = [];
    public string[] Tags { get; init; } = [];
    public DateTime FirstSeen { get; init; }
    public DateTime LastSeen { get; init; }
    public DateTime? ContentChanged { get; init; }
    // When this profile's search first returned the listing
    public DateTime ProfileFirstSeen { get; init; }
    // Seen in the last successful fetch of its source for this profile
    public bool Active { get; init; }
}

public sealed class VacancyView
{
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public DateTime FirstSeen { get; init; }
    public DateTime LastSeen { get; init; }
    public string? Status { get; init; }
    public DateTime? StatusAt { get; init; }
    public string? StatusNote { get; init; }
    public string? Verdict { get; init; }
    public short? Priority { get; init; }
    public string? VerdictReason { get; init; }
    public string? VerdictMethod { get; init; }
    public string? RulesVersion { get; init; }

    public List<PostingView> Postings { get; } = [];

    public bool Active => Postings.Any(p => p.Active);
    // When this profile first had the vacancy: "new" for the profile is relative to this
    public DateTime ProfileFirstSeen => Postings.Min(p => p.ProfileFirstSeen);
    public DateTime? ContentChanged => Postings.Max(p => p.ContentChanged);
    public DateTime? Published => Postings.Max(p => p.Published);
    // Listing whose details represent the vacancy: an active one with a salary first, else the newest
    public PostingView Main => Postings.OrderByDescending(p => p.Active)
        .ThenByDescending(p => p.SalaryMin != null || p.SalaryMax != null)
        .ThenByDescending(p => p.Published ?? p.FirstSeen).First();
}

// Read side shared by the UI, the report and the verdict exchange
public sealed class VacancyQueries(VacancyDb db)
{
    // Vacancies of one profile with their listings in it and the marks of the profile's user, whoever is looking. Active ones always; with includeMarked also
    // vacancies the user marked (applied / star / hidden) that are no longer in any feed; with
    // firstSeenSince also inactive listings the profile first got at or after that time.
    public async Task<List<VacancyView>> ProfileVacanciesAsync(string profileId, bool includeMarked = false,
        DateTime? firstSeenSince = null)
    {
        await using var conn = await db.OpenAsync();
        var postings = (await conn.QueryAsync<PostingView>("""
            select p.id, p.vacancy_id, p.source, p.url, p.title, p.company, p.location, p.salary,
                   p.salary_min, p.salary_max, p.salary_currency, p.published, p.reservation, p.rubrics, p.tags,
                   p.first_seen, p.last_seen, p.content_changed, pp.first_seen as profile_first_seen,
                   coalesce(pp.last_seen >= sf.last_ok_at, false) as active
            from posting_profiles pp
            join postings p on p.id = pp.posting_id
            join vacancies v on v.id = p.vacancy_id
            left join source_fetches sf on sf.profile_id = pp.profile_id and sf.source = p.source
            left join user_marks m on m.vacancy_id = v.id
                 and m.user_id = coalesce((select owner_id from profiles where id = @profileId), 1)
            where pp.profile_id = @profileId
              and (pp.last_seen >= sf.last_ok_at
                   or (@includeMarked and m.status is not null)
                   or pp.first_seen >= @firstSeenSince)
            """, new { profileId, includeMarked, firstSeenSince })).ToList();
        if (postings.Count == 0) return [];

        var ids = postings.Select(p => p.VacancyId).Distinct().ToArray();
        var vacancies = (await conn.QueryAsync<VacancyView>("""
            select v.id, v.title, v.company, v.first_seen, v.last_seen, m.status, m.status_at, m.note as status_note,
                   vv.verdict, vv.priority, vv.reason as verdict_reason, vv.method as verdict_method, vv.rules_version
            from vacancies v
            left join vacancy_verdicts vv on vv.vacancy_id = v.id and vv.profile_id = @profileId
            left join user_marks m on m.vacancy_id = v.id
                 and m.user_id = coalesce((select owner_id from profiles where id = @profileId), 1)
            where v.id = any(@ids)
            """, new { profileId, ids })).ToDictionary(v => v.Id);

        foreach (var p in postings) vacancies[p.VacancyId].Postings.Add(p);
        return vacancies.Values.ToList();
    }

    public sealed record ProfileCount(string ProfileId, int Active, int New);

    // Per profile: active vacancies without applied / hidden, and how many of them are new in its last scan
    public async Task<List<ProfileCount>> ProfileCountsAsync()
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<ProfileCount>("""
            select x.profile_id, count(*)::int as active,
                   count(*) filter (where x.first_seen >= ls.at)::int as new
            from (
                select pp.profile_id, p.vacancy_id, min(pp.first_seen) as first_seen
                from posting_profiles pp
                join postings p on p.id = pp.posting_id
                left join source_fetches sf on sf.profile_id = pp.profile_id and sf.source = p.source
                group by pp.profile_id, p.vacancy_id
                having bool_or(pp.last_seen >= sf.last_ok_at)
            ) x
            left join profiles pr on pr.id = x.profile_id
            left join user_marks m on m.vacancy_id = x.vacancy_id and m.user_id = coalesce(pr.owner_id, 1)
            left join (
                select unnest(profiles) as profile_id, max(started_at) as at
                from scan_runs where finished_at is not null group by 1
            ) ls on ls.profile_id = x.profile_id
            where m.status is null or m.status = 'star'
            group by x.profile_id
            """)).ToList();
    }

    // Per profile: a search of one profile must not make the others' vacancies stop being new
    public async Task<DateTime?> LastScanAsync(string profileId)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<DateTime?>(
            "select max(started_at) from scan_runs where finished_at is not null and @profileId = any(profiles)", new { profileId });
    }

    public sealed record ScanRunRow(long Id, DateTime StartedAt, DateTime? FinishedAt, int PostingsSeen, int PostingsNew,
        int VacanciesNew, string Errors);

    // Scans that included at least one of the given profiles
    public async Task<List<ScanRunRow>> ScanRunsSinceAsync(DateTime since, string[] profileIds)
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<ScanRunRow>("""
            select id, started_at, finished_at, postings_seen, postings_new, vacancies_new, errors::text as errors
            from scan_runs where started_at >= @since and profiles && @profileIds order by id
            """, new { since, profileIds })).ToList();
    }

    public async Task<string?> GetStateAsync(string key)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<string?>("select value from app_state where key = @key", new { key });
    }

    public async Task SetStateAsync(string key, string value)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("""
            insert into app_state (key, value) values (@key, @value)
            on conflict (key) do update set value = excluded.value
            """, new { key, value });
    }
}
