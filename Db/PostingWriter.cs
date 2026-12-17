using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace JobsScanner.Db;

// One listing as the writer takes it: either fresh from a source or imported from last-scan.json
public sealed record PostingInput(
    string Source, string Url, string Title, string Company, string Location, string Salary,
    DateTimeOffset? Published, bool? Reservation, string Description,
    IReadOnlyList<string> Rubrics, IReadOnlyList<string> Tags,
    DateTime FirstSeen, DateTime LastSeen,
    // false for imported rows: last-scan.json has no descriptions, so the hash would be meaningless
    bool HashKnown = true)
{
    public static PostingInput FromScan(Vacancy v, DateTime runAt) => new(
        v.Source, v.Url, v.Title, v.Company, v.Location, v.Salary, v.Published, v.Reservation,
        v.Text, v.Rubrics, v.Tags, runAt, runAt);

    public string ContentHash() => HashKnown
        ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            // Djinni's "віддалено" is not in the feed: it only says the profile searched for remote jobs, and
            // profiles that differ in that would keep marking the same listing as changed
            string.Join("\n", Title, Company, Source == "djinni" ? "" : Location, Salary, Description))))
        : "";
}

public sealed record ScanError(string Profile, string Source, string Error);

public sealed record RecordResult(int Seen, int NewPostings, int NewVacancies, int Attached);

// Writes listings into the unified model and attaches each new listing to a vacancy:
//   same URL                                   -> same listing (fields, last_seen, content change)
//   exact   same title_norm + company_key      -> same vacancy
//   words   same title_words + company_key     -> same vacancy ("Engineer" = "Developer", "(Remote)" dropped)
//   fuzzy   same company, title similarity >= FuzzyWithCompany and the same seniority / numbers
//           or one side without a company (Djinni RSS): similarity >= FuzzyNoCompany, another site,
//           published within NoCompanyDays, and exactly one such candidate
//   new     anything else
// Candidates must have been seen within MatchWindow. Two different non-empty companies never match.
public sealed class PostingWriter(VacancyDb db)
{
    public static readonly TimeSpan MatchWindow = TimeSpan.FromDays(60);
    public const double FuzzyWithCompany = 0.85;
    public const double FuzzyNoCompany = 0.9;
    public const int NoCompanyDays = 3;

    public async Task<long> StartRunAsync(IEnumerable<string> profiles, DateTime startedAt)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<long>(
            "insert into scan_runs (started_at, profiles) values (@startedAt, @profiles) returning id",
            new { startedAt, profiles = profiles.ToArray() });
    }

    public async Task FinishRunAsync(long runId, DateTime finishedAt, int seen, int newPostings, int newVacancies,
        IEnumerable<ScanError> errors)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("""
            update scan_runs set finished_at = @finishedAt, postings_seen = @seen, postings_new = @newPostings,
                                 vacancies_new = @newVacancies, errors = @errors::jsonb
            where id = @runId
            """,
            new { runId, finishedAt, seen, newPostings, newVacancies, errors = JsonSerializer.Serialize(errors, JsonSerializerOptions.Web) });
    }

    // A successful fetch makes exactly the listings seen at `at` the active ones for (profile, source);
    // a failed one only records the error and keeps the previous listings active.
    public async Task MarkFetchAsync(string profileId, string source, DateTime at, string? error)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync(error == null
            ? """
              insert into source_fetches (profile_id, source, last_ok_at) values (@profileId, @source, @at)
              on conflict (profile_id, source) do update set last_ok_at = excluded.last_ok_at
              """
            : """
              insert into source_fetches (profile_id, source, last_error, last_error_at) values (@profileId, @source, @error, @at)
              on conflict (profile_id, source) do update set last_error = excluded.last_error, last_error_at = excluded.last_error_at
              """,
            new { profileId, source, at, error });
    }

    // All listings one profile returned, in one transaction
    public async Task<RecordResult> RecordAsync(string profileId, IEnumerable<PostingInput> postings)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        int seen = 0, newPostings = 0, newVacancies = 0, attached = 0;
        foreach (var p in postings.DistinctBy(p => p.Url))
        {
            seen++;
            var (postingId, outcome, postingFirstSeen) = await UpsertPostingAsync(conn, tx, p);
            if (outcome != Outcome.Updated) newPostings++;
            if (outcome == Outcome.NewVacancy) newVacancies++;
            if (outcome == Outcome.Attached) attached++;
            await conn.ExecuteAsync("""
                insert into posting_profiles (posting_id, profile_id, first_seen, last_seen)
                values (@postingId, @profileId, @firstSeen, @lastSeen)
                on conflict (posting_id, profile_id) do update
                    set last_seen = greatest(posting_profiles.last_seen, excluded.last_seen)
                """, new
            {
                // A URL known from seen.json keeps its old first-seen time in the profile too (not "new")
                postingId, profileId, firstSeen = postingFirstSeen < p.FirstSeen ? postingFirstSeen : p.FirstSeen,
                lastSeen = p.LastSeen
            }, tx);
        }
        await tx.CommitAsync();
        return new RecordResult(seen, newPostings, newVacancies, attached);
    }

    private enum Outcome { Updated, Attached, NewVacancy }

    private sealed record ExistingPosting(long Id, long VacancyId, string ContentHash);
    private sealed record LegacyRow(DateTime FirstSeen, string? Status, DateTime? StatusAt, string? StatusNote);
    private sealed record Candidate(long Id, string TitleWords, float Sim); // similarity() returns real

    private static async Task<(long Id, Outcome Outcome, DateTime FirstSeen)> UpsertPostingAsync(NpgsqlConnection conn, NpgsqlTransaction tx, PostingInput p)
    {
        var salary = SalaryParser.Parse(p.Salary);
        var hash = p.ContentHash();
        var fields = new
        {
            p.Source, p.Url, p.Title, p.Company, p.Location, p.Salary,
            SalaryMin = salary?.Min, SalaryMax = salary?.Max, SalaryCurrency = salary?.Currency,
            // Npgsql writes timestamptz only from UTC values
            Published = p.Published?.ToUniversalTime(), p.Reservation, p.Description, ContentHash = hash,
            Rubrics = p.Rubrics.ToArray(), Tags = p.Tags.ToArray(), p.FirstSeen, p.LastSeen
        };

        var existing = await conn.QuerySingleOrDefaultAsync<ExistingPosting>(
            "select id, vacancy_id, content_hash from postings where url = @Url", fields, tx);
        if (existing != null)
        {
            // An empty stored hash means "unknown" (imported row): fill it in without flagging a change
            var changed = existing.ContentHash != "" && hash != "" && existing.ContentHash != hash;
            await conn.ExecuteAsync("""
                update postings set
                    title = @Title, company = @Company,
                    location = case when @Location = '' then location else @Location end, salary = @Salary,
                    salary_min = @SalaryMin, salary_max = @SalaryMax, salary_currency = @SalaryCurrency,
                    published = coalesce(@Published, published), reservation = coalesce(@Reservation, reservation),
                    description = case when @ContentHash = '' then description else @Description end,
                    content_hash = case when @ContentHash = '' then content_hash else @ContentHash end,
                    content_changed = case when @Changed then @LastSeen else content_changed end,
                    rubrics = @Rubrics, tags = @Tags,
                    last_seen = greatest(last_seen, @LastSeen)
                where id = @Id
                """, new DynamicParameters(fields).With(new { existing.Id, Changed = changed }), tx);
            await TouchVacancyAsync(conn, tx, existing.VacancyId, p.LastSeen);
            return (existing.Id, Outcome.Updated, p.FirstSeen);
        }

        var legacy = await conn.QuerySingleOrDefaultAsync<LegacyRow>(
            "select first_seen, status, status_at, status_note from legacy_seen where url = @Url", fields, tx);
        var firstSeen = legacy != null && legacy.FirstSeen < p.FirstSeen ? legacy.FirstSeen : p.FirstSeen;

        var keys = new
        {
            TitleNorm = VacancyKeys.Normalize(p.Title),
            TitleWords = VacancyKeys.TitleWords(p.Title),
            CompanyKey = VacancyKeys.CompanyKey(p.Company),
            Since = p.FirstSeen - MatchWindow
        };
        var (vacancyId, method, score) = await FindVacancyAsync(conn, tx, p, keys.TitleNorm, keys.TitleWords, keys.CompanyKey, keys.Since);

        var outcome = vacancyId != null ? Outcome.Attached : Outcome.NewVacancy;
        if (vacancyId == null)
            vacancyId = await conn.ExecuteScalarAsync<long>("""
                insert into vacancies (title, company, title_norm, title_words, company_key, first_seen, last_seen)
                values (@Title, @Company, @TitleNorm, @TitleWords, @CompanyKey, @FirstSeen, @LastSeen)
                returning id
                """, new { p.Title, p.Company, keys.TitleNorm, keys.TitleWords, keys.CompanyKey, FirstSeen = firstSeen, p.LastSeen }, tx);
        else
        {
            await TouchVacancyAsync(conn, tx, vacancyId.Value, p.LastSeen);
            // A vacancy first seen without a company (Djinni) takes the company of a later listing
            if (keys.CompanyKey != "")
                await conn.ExecuteAsync("""
                    update vacancies set company = @Company, company_key = @CompanyKey
                    where id = @vacancyId and company_key = ''
                    """, new { p.Company, keys.CompanyKey, vacancyId }, tx);
        }

        // A mark the owner once set on this URL (before the DB existed) carries over to its vacancy
        if (legacy?.Status != null)
            await conn.ExecuteAsync("""
                insert into user_marks (user_id, vacancy_id, status, status_at, note)
                values (@OwnerId, @vacancyId, @Status, coalesce(@StatusAt, now()), @StatusNote)
                on conflict (user_id, vacancy_id) do nothing
                """, new { Accounts.OwnerId, legacy.Status, legacy.StatusAt, legacy.StatusNote, vacancyId }, tx);

        var id = await conn.ExecuteScalarAsync<long>("""
            insert into postings (vacancy_id, source, url, title, company, location, salary,
                                  salary_min, salary_max, salary_currency, published, reservation,
                                  description, content_hash, rubrics, tags, first_seen, last_seen, match_method, match_score)
            values (@VacancyId, @Source, @Url, @Title, @Company, @Location, @Salary,
                    @SalaryMin, @SalaryMax, @SalaryCurrency, @Published, @Reservation,
                    @Description, @ContentHash, @Rubrics, @Tags, @FirstSeenEff, @LastSeen, @Method, @Score)
            returning id
            """, new DynamicParameters(fields).With(new
            {
                VacancyId = vacancyId, FirstSeenEff = firstSeen, Method = method, Score = score
            }), tx);
        return (id, outcome, firstSeen);
    }

    private static async Task<(long? Id, string Method, float? Score)> FindVacancyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PostingInput p,
        string titleNorm, string titleWords, string companyKey, DateTime since)
    {
        if (titleNorm == "") return (null, "new", null);

        if (companyKey != "")
        {
            var exact = await conn.QueryFirstOrDefaultAsync<long?>("""
                select id from vacancies
                where title_norm = @titleNorm and company_key = @companyKey and last_seen >= @since
                order by last_seen desc limit 1
                """, new { titleNorm, companyKey, since }, tx);
            if (exact != null) return (exact, "exact", null);

            if (titleWords == "") return (null, "new", null);

            var words = await conn.QueryFirstOrDefaultAsync<long?>("""
                select id from vacancies
                where title_words = @titleWords and company_key = @companyKey and last_seen >= @since
                order by last_seen desc limit 1
                """, new { titleWords, companyKey, since }, tx);
            if (words != null) return (words, "words", null);

            var fuzzy = (await conn.QueryAsync<Candidate>("""
                select id, title_words, similarity(title_words, @titleWords) as sim from vacancies
                where company_key = @companyKey and last_seen >= @since and title_words % @titleWords
                  and similarity(title_words, @titleWords) >= @min
                order by sim desc, last_seen desc limit 5
                """, new { titleWords, companyKey, since, min = FuzzyWithCompany }, tx))
                .FirstOrDefault(c => VacancyKeys.SameLevelAndNumbers(c.TitleWords, titleWords));
            if (fuzzy != null) return (fuzzy.Id, "fuzzy", fuzzy.Sim);
        }

        if (titleWords == "") return (null, "new", null);

        // One side has no company: only a near-identical title, on another site, published about the same
        // time, and only when that is unambiguous (two candidates = two different jobs with one title)
        var near = (await conn.QueryAsync<Candidate>("""
            select v.id, v.title_words, similarity(v.title_words, @titleWords) as sim from vacancies v
            where v.last_seen >= @since and v.title_words % @titleWords
              and similarity(v.title_words, @titleWords) >= @min
              and (@companyKey = '' or v.company_key = '')
              and not exists (select 1 from postings x where x.vacancy_id = v.id and x.source = @source)
              and exists (
                  select 1 from postings x where x.vacancy_id = v.id
                    and abs(extract(epoch from coalesce(x.published, x.first_seen) - @when)) <= @days * 86400)
            order by sim desc limit 2
            """, new
        {
            titleWords, companyKey, since, min = FuzzyNoCompany, source = p.Source, days = NoCompanyDays,
            when = p.Published?.UtcDateTime ?? p.FirstSeen
        }, tx)).ToList();
        if (near.Count == 1 && VacancyKeys.SameLevelAndNumbers(near[0].TitleWords, titleWords))
            return (near[0].Id, "fuzzy", near[0].Sim);

        return (null, "new", null);
    }

    private static Task TouchVacancyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long vacancyId, DateTime lastSeen) =>
        conn.ExecuteAsync("update vacancies set last_seen = greatest(last_seen, @lastSeen) where id = @vacancyId",
            new { vacancyId, lastSeen }, tx);
}

internal static class DynamicParametersExtensions
{
    public static DynamicParameters With(this DynamicParameters p, object more)
    {
        p.AddDynamicParams(more);
        return p;
    }
}
