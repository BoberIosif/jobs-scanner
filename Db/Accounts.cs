using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;

namespace JobsScanner.Db;

public sealed class UserRow
{
    public long Id { get; init; }
    public string Login { get; init; } = "";
    public string Role { get; init; } = "user";
    public bool Disabled { get; init; }
    public bool HasPassword { get; init; }
    public int? ProfileLimit { get; init; }
    public bool AiEnabled { get; init; }
    public int AiDailyLimit { get; init; }
    public string RulesGlobal { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public DateTime LastVisitAt { get; init; }

    public bool IsOwner => Role == "owner";
}

// Users, passwords, sessions, the shared registration link and one-time reset links.
// Tokens are 256-bit random strings; the DB keeps only their hashes (except the registration link, which
// the owner copies again and again and which only lets someone create an ordinary account).
public sealed class Accounts(VacancyDb db)
{
    public const long OwnerId = 1;
    public const int PauseAfterDays = 5;
    public const int MaxUsers = 50;
    public static readonly TimeSpan SessionLife = TimeSpan.FromDays(90);
    public static readonly TimeSpan ResetLife = TimeSpan.FromHours(24);

    private const string RegisterKey = "register_token";
    private const int Iterations = 210_000;

    private const string SelectUser = """
        select id, login, role, disabled, password_hash is not null as has_password, profile_limit, ai_enabled, ai_daily_limit,
               rules_global, created_at, last_visit_at
        from users
        """;

    // ---- passwords and tokens

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, 32);
        return $"v1${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "v1" || !int.TryParse(parts[1], out var iterations)) return false;
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[2]), iterations, HashAlgorithmName.SHA512, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    // Spends the same time on an unknown login as on a wrong password
    private static readonly Lazy<string> DummyHash = new(() => HashPassword("no such user"));

    // What is wrong with a login / password, in Ukrainian; null = fine
    public static string? CheckLogin(string? login) =>
        login != null && Regex.IsMatch(login, @"^[\p{L}\d][\p{L}\d_.-]{2,29}$") ? null : "Логін: від 3 до 30 символів, літери, цифри, крапка, дефіс.";

    public static string? CheckPassword(string? password) =>
        password is { Length: >= 8 and <= 200 } ? null : "Пароль: щонайменше 8 символів.";

    private static string Key(string login) => login.Trim().ToLowerInvariant();

    // ---- users

    public async Task<UserRow?> GetAsync(long id)
    {
        await using var conn = await db.OpenAsync();
        return await conn.QuerySingleOrDefaultAsync<UserRow>(SelectUser + " where id = @id", new { id });
    }

    public async Task<List<UserRow>> ListAsync()
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<UserRow>(SelectUser + " order by id")).ToList();
    }

    // The user's id, or null with the reason
    public async Task<(long? Id, string? Error)> RegisterAsync(string? token, string? login, string? password)
    {
        if (CheckLogin(login) is { } badLogin) return (null, badLogin);
        if (CheckPassword(password) is { } badPassword) return (null, badPassword);
        await using var conn = await db.OpenAsync();
        if (!await IsRegisterTokenAsync(token)) return (null, "Посилання для реєстрації не діє. Попроси нове.");
        if (await conn.ExecuteScalarAsync<int>("select count(*) from users") >= MaxUsers) return (null, "Місць більше немає.");
        var id = await conn.ExecuteScalarAsync<long?>("""
            insert into users (login, login_key, password_hash) values (@login, @key, @hash)
            on conflict (login_key) do nothing returning id
            """, new { login = login!.Trim(), key = Key(login), hash = HashPassword(password!) });
        return id == null ? (null, "Такий логін уже зайнятий.") : (id, null);
    }

    public async Task<long?> LoginAsync(string? login, string? password)
    {
        await using var conn = await db.OpenAsync();
        var row = await conn.QuerySingleOrDefaultAsync<(long Id, string? Hash, bool Disabled)>(
            "select id, password_hash, disabled from users where login_key = @key", new { key = Key(login ?? "") });
        var ok = VerifyPassword(password ?? "", row.Hash ?? DummyHash.Value);
        return ok && row.Hash != null && !row.Disabled ? row.Id : null;
    }

    // Sets the password and signs every device out
    public async Task SetPasswordAsync(long userId, string password)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("update users set password_hash = @hash where id = @userId", new { userId, hash = HashPassword(password) }, tx);
        await conn.ExecuteAsync("delete from user_sessions where user_id = @userId", new { userId }, tx);
        await tx.CommitAsync();
    }

    public async Task<bool> PasswordMatchesAsync(long userId, string password)
    {
        await using var conn = await db.OpenAsync();
        var hash = await conn.ExecuteScalarAsync<string?>("select password_hash from users where id = @userId", new { userId });
        return hash != null && VerifyPassword(password, hash);
    }

    // False when the login is taken
    public async Task<bool> RenameAsync(long userId, string login)
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteAsync("""
            update users set login = @login, login_key = @key
            where id = @userId and not exists (select 1 from users where login_key = @key and id <> @userId)
            """, new { userId, login = login.Trim(), key = Key(login) }) == 1;
    }

    public async Task SetGlobalRulesAsync(long userId, string text)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("update users set rules_global = @text where id = @userId", new { userId, text });
    }

    // Owner's switches for another person; the owner's own row never changes here
    public async Task<bool> UpdateAsync(long userId, int profileLimit, bool aiEnabled, int aiDailyLimit, bool disabled)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var done = await conn.ExecuteAsync("""
            update users set profile_limit = @profileLimit, ai_enabled = @aiEnabled, ai_daily_limit = @aiDailyLimit, disabled = @disabled
            where id = @userId and role <> 'owner'
            """, new { userId, profileLimit, aiEnabled, aiDailyLimit, disabled }, tx) == 1;
        if (done && disabled) await conn.ExecuteAsync("delete from user_sessions where user_id = @userId", new { userId }, tx);
        await tx.CommitAsync();
        return done;
    }

    // Records a visit. True when the user was away long enough for their profiles to have been paused.
    public async Task<bool> VisitAsync(long userId, DateTime now)
    {
        await using var conn = await db.OpenAsync();
        var before = await conn.ExecuteScalarAsync<DateTime?>("""
            with old as (select id, last_visit_at from users where id = @userId and last_visit_at < @recent for update)
            update users u set last_visit_at = @now from old where u.id = old.id
            returning old.last_visit_at
            """, new { userId, now, recent = now.AddMinutes(-10) });
        return before < now.AddDays(-PauseAfterDays);
    }

    // ---- sessions

    public async Task<string> StartSessionAsync(long userId, DateTime now)
    {
        var token = NewToken();
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("delete from user_sessions where expires_at < @now", new { now });
        await conn.ExecuteAsync(
            "insert into user_sessions (token_hash, user_id, created_at, expires_at) values (@hash, @userId, @now, @until)",
            new { hash = HashToken(token), userId, now, until = now + SessionLife });
        return token;
    }

    public async Task<UserRow?> BySessionAsync(string? token, DateTime now)
    {
        if (string.IsNullOrEmpty(token)) return null;
        await using var conn = await db.OpenAsync();
        return await conn.QuerySingleOrDefaultAsync<UserRow>(SelectUser + """
             where not disabled and id = (select user_id from user_sessions where token_hash = @hash and expires_at > @now)
            """, new { hash = HashToken(token), now });
    }

    public async Task EndSessionAsync(string token)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("delete from user_sessions where token_hash = @hash", new { hash = HashToken(token) });
    }

    // ---- links

    public async Task<string?> RegisterTokenAsync()
    {
        await using var conn = await db.OpenAsync();
        return await conn.ExecuteScalarAsync<string?>("select value from app_state where key = @RegisterKey", new { RegisterKey });
    }

    public async Task<bool> IsRegisterTokenAsync(string? token)
    {
        var current = await RegisterTokenAsync();
        return current != null && !string.IsNullOrEmpty(token) &&
               CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(current));
    }

    // A new link (the old one stops working), or null to switch registration off
    public async Task<string?> SetRegisterLinkAsync(bool on)
    {
        var token = on ? NewToken() : null;
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync(token == null
            ? "delete from app_state where key = @RegisterKey"
            : "insert into app_state (key, value) values (@RegisterKey, @token) on conflict (key) do update set value = excluded.value",
            new { RegisterKey, token });
        return token;
    }

    // A one-time link for the user's new password; earlier unused ones stop working
    public async Task<string?> CreateResetLinkAsync(long userId, DateTime now)
    {
        var token = NewToken();
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("delete from reset_links where user_id = @userId or expires_at < @now", new { userId, now }, tx);
        var made = await conn.ExecuteAsync("""
            insert into reset_links (token_hash, user_id, expires_at)
            select @hash, id, @until from users where id = @userId and role <> 'owner'
            """, new { hash = HashToken(token), userId, until = now + ResetLife }, tx);
        await tx.CommitAsync();
        return made == 1 ? token : null;
    }

    public async Task<(long? Id, string? Error)> ResetAsync(string? token, string? password, DateTime now)
    {
        if (CheckPassword(password) is { } bad) return (null, bad);
        long? userId;
        await using (var conn = await db.OpenAsync())
            userId = await conn.ExecuteScalarAsync<long?>("""
                update reset_links set used_at = @now where token_hash = @hash and used_at is null and expires_at > @now
                returning user_id
                """, new { hash = HashToken(token ?? ""), now });
        if (userId == null) return (null, "Посилання вже використане або застаріло. Попроси нове.");
        await SetPasswordAsync(userId.Value, password!);
        return (userId, null);
    }
}
