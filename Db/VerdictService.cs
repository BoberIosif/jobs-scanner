using System.Text.Json.Serialization;
using Dapper;

namespace JobsScanner.Db;

// What `--pending` prints for the judging model, and what `--verdicts-import` takes back
public sealed record PendingBatch(
    [property: JsonPropertyName("rules")] PendingRules Rules,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("items")] List<PendingItem> Items);

public sealed record PendingRules(
    [property: JsonPropertyName("global")] string Global,
    [property: JsonPropertyName("profiles")] Dictionary<string, PendingProfileRules> Profiles);

public sealed record PendingProfileRules(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("rulesVersion")] string RulesVersion,
    [property: JsonPropertyName("text")] string Text,
    // "About me" of the profile's user; rules.global is the owner's, kept for older report scripts
    [property: JsonPropertyName("global")] string Global);

public sealed record PendingItem(
    [property: JsonPropertyName("vacancyId")] long VacancyId,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("rulesVersion")] string RulesVersion,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("company")] string Company,
    [property: JsonPropertyName("salary")] string Salary,
    [property: JsonPropertyName("locations")] List<string> Locations,
    [property: JsonPropertyName("sources")] List<string> Sources,
    [property: JsonPropertyName("rubrics")] List<string> Rubrics,
    [property: JsonPropertyName("snippet")] string Snippet);

public sealed class VerdictInput
{
    [JsonPropertyName("vacancyId")] public long VacancyId { get; set; }
    [JsonPropertyName("profile")] public string Profile { get; set; } = "";
    [JsonPropertyName("verdict")] public string Verdict { get; set; } = "";
    [JsonPropertyName("priority")] public short? Priority { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("rulesVersion")] public string RulesVersion { get; set; } = "";
}

public sealed class VerdictBatch
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("verdicts")] public List<VerdictInput> Verdicts { get; set; } = [];
}

public sealed record ImportResult(int Saved, int Stale, int Invalid, List<string> Problems);

// Relevance verdicts per vacancy and profile. Only judged profiles (Profile.Judged) get verdicts;
// vacancies the profile's user marked applied / hidden are never sent to the model.
public sealed class VerdictService(VacancyDb db)
{
    public const int SnippetLength = 600;
    private static readonly string[] Verdicts = ["keep", "drop", "check"];

    // Vacancies active in the profile that have no verdict under the current rules
    private const string UnjudgedSql = """
        with act as (
            select distinct p.vacancy_id
            from posting_profiles pp
            join postings p on p.id = pp.posting_id
            join source_fetches sf on sf.profile_id = pp.profile_id and sf.source = p.source
            where pp.profile_id = @profile and pp.last_seen >= sf.last_ok_at
        )
        select v.id from act
        join vacancies v on v.id = act.vacancy_id
        left join vacancy_verdicts vv on vv.vacancy_id = v.id and vv.profile_id = @profile
        left join user_marks m on m.vacancy_id = v.id
             and m.user_id = coalesce((select owner_id from profiles where id = @profile), 1)
        where (m.status is null or m.status = 'star')
          and (vv.vacancy_id is null or vv.rules_version <> @version)
        """;

    // Copies a verdict the model gave to another vacancy with the same normalized title in the same
    // profile and rules version ("title cache"). Only firm keep / drop are copied; "check" stays for the model.
    public async Task<int> ApplyTitleCacheAsync(string profile, string version, DateTime now)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteAsync($"""
            insert into vacancy_verdicts (vacancy_id, profile_id, verdict, priority, reason, method, model, rules_version, judged_at)
            select distinct on (v.id) v.id, @profile, src.verdict, src.priority,
                   'як «' || sv.title || '» #' || sv.id, 'title-cache', null, @version, @now
            from vacancies v
            join vacancies sv on sv.title_norm = v.title_norm and sv.id <> v.id
            join vacancy_verdicts src on src.vacancy_id = sv.id and src.profile_id = @profile
                 and src.rules_version = @version and src.method in ('ai', 'manual') and src.verdict in ('keep', 'drop')
            where v.id in ({UnjudgedSql})
            order by v.id, src.judged_at desc
            on conflict (vacancy_id, profile_id) do update set
                verdict = excluded.verdict, priority = excluded.priority, reason = excluded.reason,
                method = excluded.method, model = excluded.model, rules_version = excluded.rules_version,
                judged_at = excluded.judged_at
            """, new { profile, version, now });
    }

    public async Task<int> CountUnjudgedAsync(string profile, string version)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<int>($"select count(*) from ({UnjudgedSql}) x", new { profile, version });
    }

    private sealed record PendingRow(long Id, string Title, string Company, DateTime FirstSeen);
    // A class, not a positional record: Dapper can't bind text[] to a constructor parameter
    private sealed class PostingRow
    {
        public long VacancyId { get; init; }
        public string Source { get; init; } = "";
        public string Location { get; init; } = "";
        public string Salary { get; init; } = "";
        public string Description { get; init; } = "";
        public string[] Rubrics { get; init; } = [];
    }

    // The owner's vacancies first, then the newest; at most `limit` across all judged profiles. Other users
    // get at most their daily number, and what is over it is not counted as waiting.
    public async Task<PendingBatch> PendingAsync(IReadOnlyList<Profile> profiles, int limit)
    {
        await using var conn = await db.OpenAsync();
        var rulesOut = new Dictionary<string, PendingProfileRules>();
        var all = new List<(Profile Profile, string Version, PendingRow Row)>();
        foreach (var profile in profiles.Where(p => p.Judged))
        {
            var version = profile.RulesVersion;
            rulesOut[profile.Id] = new PendingProfileRules(profile.Title, version, profile.Rules, profile.GlobalRules);
            var rows = await conn.QueryAsync<PendingRow>($"""
                select id, title, company, first_seen from vacancies where id in ({UnjudgedSql})
                """, new { profile = profile.Id, version });
            all.AddRange(rows.Select(r => (profile, version, r)));
        }

        var allowed = new List<(Profile Profile, string Version, PendingRow Row)>();
        foreach (var user in all.GroupBy(x => x.Profile.OwnerId))
        {
            var newest = user.OrderByDescending(x => x.Row.FirstSeen).ThenBy(x => x.Row.Id);
            if (user.First().Profile.AiDailyLimit is not { } daily)
            {
                allowed.AddRange(newest);
                continue;
            }
            var used = await conn.ExecuteScalarAsync<int>("""
                select count(*) from vacancy_verdicts vv join profiles p on p.id = vv.profile_id
                where p.owner_id = @owner and vv.method = 'ai' and vv.judged_at > now() - interval '24 hours'
                """, new { owner = user.Key });
            allowed.AddRange(newest.Take(Math.Max(0, daily - used)));
        }

        var picked = allowed.OrderByDescending(x => x.Profile.OwnerId == Accounts.OwnerId)
            .ThenByDescending(x => x.Row.FirstSeen).ThenBy(x => x.Row.Id).Take(limit).ToList();
        var ids = picked.Select(x => x.Row.Id).Distinct().ToArray();
        var postings = (await conn.QueryAsync<PostingRow>("""
            select vacancy_id, source, location, salary, description, rubrics from postings
            where vacancy_id = any(@ids) order by last_seen desc
            """, new { ids })).ToLookup(p => p.VacancyId);

        var items = picked.Select(x =>
        {
            var ps = postings[x.Row.Id].ToList();
            var description = ps.Select(p => p.Description).OrderByDescending(d => d.Length).FirstOrDefault() ?? "";
            return new PendingItem(
                x.Row.Id, x.Profile.Id, x.Version, x.Row.Title, x.Row.Company,
                ps.Select(p => p.Salary).FirstOrDefault(s => s != "") ?? "",
                ps.Select(p => p.Location).Where(l => l != "").Distinct().Take(5).ToList(),
                ps.Select(p => p.Source).Distinct().ToList(),
                ps.SelectMany(p => p.Rubrics).Distinct().ToList(),
                description.Length > SnippetLength ? description[..SnippetLength].TrimEnd() + "…" : description.Trim());
        }).ToList();

        var ownerGlobal = profiles.FirstOrDefault(p => p.OwnerId == Accounts.OwnerId)?.GlobalRules ?? "";
        return new PendingBatch(new PendingRules(ownerGlobal, rulesOut), allowed.Count, items);
    }

    // Saves the model's verdicts. A verdict made under rules that changed since `--pending` is stale and
    // skipped (the vacancy comes back in the next batch); unknown vacancies / profiles / values are invalid.
    public async Task<ImportResult> ImportAsync(VerdictBatch batch, IReadOnlyList<Profile> profiles, DateTime now)
    {
        var judged = profiles.Where(p => p.Judged).ToDictionary(p => p.Id);
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        int saved = 0, stale = 0, invalid = 0;
        var problems = new List<string>();
        foreach (var v in batch.Verdicts)
        {
            string? problem =
                !Verdicts.Contains(v.Verdict) ? $"unknown verdict '{v.Verdict}'" :
                !judged.ContainsKey(v.Profile) ? $"profile '{v.Profile}' has no rules" :
                v.Priority is < 1 or > 3 ? $"priority {v.Priority} not in 1..3" :
                !await conn.ExecuteScalarAsync<bool>("select exists (select 1 from vacancies where id = @VacancyId)", v, tx)
                    ? "no such vacancy" : null;
            if (problem != null)
            {
                invalid++;
                problems.Add($"#{v.VacancyId} {v.Profile}: {problem}");
                continue;
            }
            if (v.RulesVersion != judged[v.Profile].RulesVersion)
            {
                stale++;
                continue;
            }
            await conn.ExecuteAsync("""
                insert into vacancy_verdicts (vacancy_id, profile_id, verdict, priority, reason, method, model, rules_version, judged_at)
                values (@VacancyId, @Profile, @Verdict, @Priority, @Reason, 'ai', @Model, @RulesVersion, @Now)
                on conflict (vacancy_id, profile_id) do update set
                    verdict = excluded.verdict, priority = excluded.priority, reason = excluded.reason,
                    method = excluded.method, model = excluded.model, rules_version = excluded.rules_version,
                    judged_at = excluded.judged_at
                """, new
            {
                v.VacancyId, v.Profile, v.Verdict, Priority = v.Verdict == "drop" ? null : v.Priority,
                v.Reason, batch.Model, v.RulesVersion, Now = now
            }, tx);
            saved++;
        }
        await tx.CommitAsync();
        return new ImportResult(saved, stale, invalid, problems);
    }
}
