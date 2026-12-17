using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace JobsScanner.Db;

public sealed class ProfileRow
{
    public string Id { get; init; } = "";
    public long OwnerId { get; init; }
    public string OwnerLogin { get; init; } = "";
    public string Title { get; init; } = "";
    public bool Enabled { get; init; }
    public string Config { get; init; } = "{}";
    public string? Form { get; init; }
    public string Rules { get; init; } = "";
    public string GlobalRules { get; init; } = "";
    public bool AiEnabled { get; init; }
    public int AiDailyLimit { get; init; }
    // The user has not opened the site for Accounts.PauseAfterDays (never for the owner), or is switched off
    public bool Paused { get; init; }

    public Profile ToProfile()
    {
        var p = JsonSerializer.Deserialize<Profile>(Config) ?? new Profile();
        p.Id = Id;
        p.Title = Title;
        p.Enabled = Enabled;
        p.OwnerId = OwnerId;
        p.Rules = Rules;
        p.GlobalRules = GlobalRules;
        p.AiAllowed = OwnerId == Accounts.OwnerId || AiEnabled;
        p.AiDailyLimit = OwnerId == Accounts.OwnerId ? null : AiDailyLimit;
        return p;
    }
}

// Search profiles. They used to be profiles.json + filter-rules.md; SeedAsync takes those over once.
public sealed class ProfileStore(VacancyDb db)
{
    private const string SeededKey = "profiles_seeded";

    private static readonly string Select = $"""
        select p.id, p.owner_id, u.login as owner_login, p.title, p.enabled, p.config::text as config, p.form::text as form, p.rules,
               u.rules_global as global_rules, u.ai_enabled, u.ai_daily_limit,
               (u.disabled or (u.role <> 'owner' and u.last_visit_at < now() - make_interval(days => {Accounts.PauseAfterDays}))) as paused
        from profiles p join users u on u.id = p.owner_id
        """;

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    // Copies profiles.json and filter-rules.md into the DB, once; later edits of the files change nothing
    public async Task<int> SeedAsync(string baseDir)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select pg_advisory_xact_lock(7177002)", transaction: tx);
        if (await conn.ExecuteScalarAsync<string?>("select value from app_state where key = @SeededKey", new { SeededKey }, tx) != null)
            return 0;

        var rules = FilterRules.Load(baseDir);
        var profiles = AppConfig.Load(baseDir).Profiles;
        for (var i = 0; i < profiles.Count; i++)
            await conn.ExecuteAsync("""
                insert into profiles (id, owner_id, title, enabled, config, rules, position)
                values (@Id, @OwnerId, @Title, @Enabled, @config::jsonb, @rulesText, @i)
                """, new
            {
                profiles[i].Id, Accounts.OwnerId, profiles[i].Title, profiles[i].Enabled, config = Serialize(profiles[i]),
                rulesText = rules.Profiles.GetValueOrDefault(profiles[i].Id, ""), i
            }, tx);
        await conn.ExecuteAsync("update users set rules_global = @Global where id = @OwnerId", new { rules.Global, Accounts.OwnerId }, tx);
        await conn.ExecuteAsync("insert into app_state (key, value) values (@SeededKey, 'yes')", new { SeededKey }, tx);
        await tx.CommitAsync();
        return profiles.Count;
    }

    public async Task<List<ProfileRow>> ListAsync(long? ownerId = null)
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<ProfileRow>(
            Select + " where (@ownerId::bigint is null or p.owner_id = @ownerId) order by p.owner_id, p.position, p.created_at, p.id",
            new { ownerId })).ToList();
    }

    public async Task<ProfileRow?> GetAsync(string id)
    {
        await using var conn = await db.OpenAsync();
        return await conn.QuerySingleOrDefaultAsync<ProfileRow>(Select + " where p.id = @id", new { id });
    }

    // Profiles a scan should fetch: switched on and their user is around
    public async Task<List<Profile>> ActiveAsync() =>
        (await ListAsync()).Where(p => p.Enabled && !p.Paused).Select(p => p.ToProfile()).ToList();

    // Null when the user already has as many active profiles as they may
    public async Task<string?> CreateAsync(long ownerId, string title, Profile config, ProfileForm? form, string rules)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (!await HasRoomAsync(conn, tx, ownerId, exceptId: null)) return null;
        var id = "p" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
        await conn.ExecuteAsync("""
            insert into profiles (id, owner_id, title, config, form, rules, position)
            values (@id, @ownerId, @title, @config::jsonb, @form::jsonb, @rules,
                    (select coalesce(max(position), 0) + 1 from profiles where owner_id = @ownerId))
            """, new { id, ownerId, title, config = Serialize(config), form = form == null ? null : Serialize(form), rules }, tx);
        await tx.CommitAsync();
        return id;
    }

    public async Task UpdateAsync(string id, string title, Profile config, ProfileForm? form, string rules)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("""
            update profiles set title = @title, config = @config::jsonb, form = @form::jsonb, rules = @rules, updated_at = now()
            where id = @id
            """, new { id, title, config = Serialize(config), form = form == null ? null : Serialize(form), rules });
    }

    // False when switching it on would exceed the user's limit
    public async Task<bool> SetEnabledAsync(string id, long ownerId, bool enabled)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (enabled && !await HasRoomAsync(conn, tx, ownerId, exceptId: id)) return false;
        await conn.ExecuteAsync("update profiles set enabled = @enabled, updated_at = now() where id = @id", new { id, enabled }, tx);
        await tx.CommitAsync();
        return true;
    }

    // The row lock on the user makes two simultaneous "create" requests count each other
    private static async Task<bool> HasRoomAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long ownerId, string? exceptId)
    {
        var limit = await conn.ExecuteScalarAsync<int?>("select profile_limit from users where id = @ownerId for update", new { ownerId }, tx);
        if (limit == null) return true;
        var active = await conn.ExecuteScalarAsync<int>(
            "select count(*) from profiles where owner_id = @ownerId and enabled and (@exceptId::text is null or id <> @exceptId)",
            new { ownerId, exceptId }, tx);
        // Switched-off profiles don't count, but nobody needs an endless list of them
        var all = await conn.ExecuteScalarAsync<int>("select count(*) from profiles where owner_id = @ownerId", new { ownerId }, tx);
        return active < limit && (exceptId != null || all < limit + 10);
    }

    // The vacancies stay (other profiles may have them); only the profile's own traces go
    public async Task DeleteAsync(string id)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        foreach (var table in new[] { "posting_profiles", "source_fetches", "vacancy_verdicts" })
            await conn.ExecuteAsync($"delete from {table} where profile_id = @id", new { id }, tx);
        await conn.ExecuteAsync("delete from profiles where id = @id", new { id }, tx);
        await tx.CommitAsync();
    }

    // Gives a profile to another user, with copies of the marks its old user set on its vacancies
    public async Task<bool> TransferAsync(string id, long toUserId)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (!await conn.ExecuteScalarAsync<bool>("select exists (select 1 from users where id = @toUserId)", new { toUserId }, tx)) return false;
        await conn.ExecuteAsync("""
            insert into user_marks (user_id, vacancy_id, status, status_at, note)
            select @toUserId, m.vacancy_id, m.status, m.status_at, m.note
            from user_marks m
            join profiles pr on pr.id = @id and pr.owner_id = m.user_id
            where m.vacancy_id in (select p.vacancy_id from posting_profiles pp join postings p on p.id = pp.posting_id where pp.profile_id = @id)
            on conflict (user_id, vacancy_id) do nothing
            """, new { id, toUserId }, tx);
        var moved = await conn.ExecuteAsync("update profiles set owner_id = @toUserId, updated_at = now() where id = @id", new { id, toUserId }, tx);
        await tx.CommitAsync();
        return moved == 1;
    }
}
