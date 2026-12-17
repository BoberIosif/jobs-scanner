using Dapper;

namespace JobsScanner.Db;

// Searches asked for from the UI. The UI process runs them one by one (ScanWorker).
public sealed class ScanQueue(VacancyDb db)
{
    public static readonly TimeSpan PerUser = TimeSpan.FromMinutes(10);

    public sealed record Waiting(long Id, string ProfileId);
    public sealed record State(string ProfileId, DateTime NotBefore, DateTime? StartedAt, DateTime? FinishedAt, string? Error);

    // Queues a search of the profiles (as one batch). A user other than the owner gets one batch per
    // PerUser: a request made too early waits its turn. Returns when it may start.
    public async Task<DateTime> EnqueueAsync(long userId, IReadOnlyCollection<string> profileIds, DateTime now)
    {
        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // Serializes the requests of one user
        await conn.ExecuteAsync("select 1 from users where id = @userId for update", new { userId }, tx);
        var last = userId == Accounts.OwnerId ? null : await conn.ExecuteScalarAsync<DateTime?>(
            "select max(not_before) from scan_requests where user_id = @userId", new { userId }, tx);
        var notBefore = last is { } l && l + PerUser > now ? l + PerUser : now;
        foreach (var profileId in profileIds)
            await conn.ExecuteAsync("""
                insert into scan_requests (profile_id, user_id, requested_at, not_before)
                values (@profileId, @userId, @now, @notBefore)
                on conflict (profile_id) where started_at is null do nothing
                """, new { profileId, userId, now, notBefore }, tx);
        await conn.ExecuteAsync("delete from scan_requests where finished_at < @old", new { old = now.AddDays(-7) }, tx);
        // A request that was already waiting keeps its time
        var starts = await conn.ExecuteScalarAsync<DateTime?>(
            "select min(not_before) from scan_requests where profile_id = any(@ids) and started_at is null", new { ids = profileIds.ToArray() }, tx);
        await tx.CommitAsync();
        return starts ?? notBefore;
    }

    public async Task<Waiting?> TakeAsync(DateTime now)
    {
        await using var conn = await db.OpenAsync();
        return await conn.QueryFirstOrDefaultAsync<Waiting>("""
            update scan_requests set started_at = @now
            where id = (select id from scan_requests where started_at is null and not_before <= @now
                        order by not_before, id limit 1 for update skip locked)
            returning id, profile_id
            """, new { now });
    }

    public async Task FinishAsync(long id, DateTime now, string? error)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("update scan_requests set finished_at = @now, error = @error where id = @id", new { id, now, error });
    }

    // Searches cut off by a restart of the UI
    public async Task CloseInterruptedAsync(DateTime now)
    {
        await using var conn = await db.OpenAsync();
        await conn.ExecuteAsync("""
            update scan_requests set finished_at = @now, error = 'перервано перезапуском'
            where started_at is not null and finished_at is null
            """, new { now });
    }

    // The newest request of each profile
    public async Task<Dictionary<string, State>> StatesAsync()
    {
        await using var conn = await db.OpenAsync();
        return (await conn.QueryAsync<State>("""
            select distinct on (profile_id) profile_id, not_before, started_at, finished_at, error
            from scan_requests order by profile_id, id desc
            """)).ToDictionary(s => s.ProfileId);
    }
}
