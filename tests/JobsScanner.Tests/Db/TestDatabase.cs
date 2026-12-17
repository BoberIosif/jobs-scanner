using Dapper;
using JobsScanner.Db;
using Npgsql;

namespace JobsScanner.Tests.Db;

// Integration tests need a throwaway Postgres server, given as an admin connection string in
// JOBS_TEST_DB (e.g. "Host=localhost;Port=55432;Username=postgres;Password=test"). Without it they are skipped.
// Each test gets its own fresh database, dropped afterwards.
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.EnvVar)))
            Skip = $"{TestDatabase.EnvVar} is not set";
    }
}

public sealed class TestDatabase : IAsyncDisposable
{
    public const string EnvVar = "JOBS_TEST_DB";

    private readonly string _admin;
    private readonly string _name;

    public VacancyDb Db { get; }
    public string ConnectionString { get; }

    private TestDatabase(string admin, string name)
    {
        _admin = admin;
        _name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        Db = new VacancyDb(ConnectionString);
    }

    public static async Task<TestDatabase> CreateAsync(bool migrate = true)
    {
        var admin = Environment.GetEnvironmentVariable(EnvVar)!;
        var name = "t_" + Guid.NewGuid().ToString("N")[..12];
        await using (var conn = new NpgsqlConnection(admin))
            await conn.ExecuteAsync($"create database {name}");
        var db = new TestDatabase(admin, name);
        if (migrate) await db.Db.MigrateAsync();
        return db;
    }

    public async Task<T> ScalarAsync<T>(string sql, object? param = null)
    {
        await using var conn = await Db.OpenAsync();
        return await conn.ExecuteScalarAsync<T>(sql, param) ?? throw new InvalidOperationException("null scalar");
    }

    public async Task<T?> ScalarOrNullAsync<T>(string sql, object? param = null)
    {
        await using var conn = await Db.OpenAsync();
        return await conn.ExecuteScalarAsync<T>(sql, param);
    }

    public async Task ExecAsync(string sql, object? param = null)
    {
        await using var conn = await Db.OpenAsync();
        await conn.ExecuteAsync(sql, param);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, object? param = null)
    {
        await using var conn = await Db.OpenAsync();
        return (await conn.QueryAsync<T>(sql, param)).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(_admin);
        await conn.ExecuteAsync($"drop database if exists {_name} with (force)");
    }
}
