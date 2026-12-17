using System.Reflection;
using Dapper;
using Npgsql;

namespace JobsScanner.Db;

// Postgres store. Every command needs JOBS_DB, a connection string,
// e.g. "Host=db;Database=jobs;Username=jobs;Password=...".
public sealed class VacancyDb : IAsyncDisposable
{
    public const string EnvVar = "JOBS_DB";

    private readonly NpgsqlDataSource _dataSource;

    static VacancyDb()
    {
        // snake_case columns -> PascalCase properties
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    // GSS (Kerberos) encryption off: the DB is on a private network, and probing for it makes the
    // Linux image print "Cannot load library libgssapi_krb5.so.2" into every scan log and report
    public VacancyDb(string connectionString) => _dataSource = NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString);

    public static VacancyDb? FromEnvironment() =>
        Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } cs ? new VacancyDb(cs) : null;

    public ValueTask<NpgsqlConnection> OpenAsync() => _dataSource.OpenConnectionAsync();

    // Applies the embedded Db/Migrations/*.sql scripts that are not applied yet, in name order,
    // each in its own transaction. An advisory lock keeps the UI and a scan from migrating at once.
    public async Task<List<string>> MigrateAsync()
    {
        await using var conn = await OpenAsync();
        await conn.ExecuteAsync("select pg_advisory_lock(7177001)");
        try
        {
            await conn.ExecuteAsync("""
                create table if not exists schema_migrations (
                    name       text primary key,
                    applied_at timestamptz not null default now())
                """);
            var applied = (await conn.QueryAsync<string>("select name from schema_migrations")).ToHashSet();
            var done = new List<string>();
            foreach (var (name, sql) in EmbeddedMigrations().Where(m => !applied.Contains(m.Name)))
            {
                await using var tx = await conn.BeginTransactionAsync();
                await conn.ExecuteAsync(sql, transaction: tx);
                await conn.ExecuteAsync("insert into schema_migrations (name) values (@name)", new { name }, tx);
                await tx.CommitAsync();
                done.Add(name);
            }
            return done;
        }
        finally
        {
            await conn.ExecuteAsync("select pg_advisory_unlock(7177001)");
        }
    }

    // Session advisory lock, held until disposed; waits for the current holder (at most 15 minutes)
    public async Task<IAsyncDisposable> LockAsync(long key)
    {
        var conn = await OpenAsync();
        try
        {
            await conn.ExecuteAsync("select pg_advisory_lock(@key)", new { key }, commandTimeout: 900);
            return new HeldLock(conn, key);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private sealed class HeldLock(NpgsqlConnection conn, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await conn.ExecuteAsync("select pg_advisory_unlock(@key)", new { key }); }
            finally { await conn.DisposeAsync(); }
        }
    }

    internal static IEnumerable<(string Name, string Sql)> EmbeddedMigrations()
    {
        var asm = Assembly.GetExecutingAssembly();
        const string prefix = "JobsScanner.Db.Migrations.";
        foreach (var resource in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream(resource)!);
            yield return (resource[prefix.Length..], reader.ReadToEnd());
        }
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
