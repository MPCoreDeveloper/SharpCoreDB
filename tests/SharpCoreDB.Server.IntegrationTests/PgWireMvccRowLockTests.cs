// <copyright file="PgWireMvccRowLockTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Requirement R-CW, R6 through the PostgreSQL wire endpoint on a multi-writer database: <c>SELECT … FOR UPDATE</c>
/// locks <b>rows</b>, not the database — two workers claim different rows with <c>SKIP LOCKED</c>, <c>NOWAIT</c> answers
/// SQLSTATE 55P03 on a held row, plain <c>FOR UPDATE</c> on another row does not wait, the locks end with the
/// transaction, and the advisory locks answer beside an open write transaction.
/// </summary>
public sealed class PgWireMvccRowLockTests : IAsyncLifetime
{
    private const string Table = "cw_locks";

    private readonly TestServerFixture _fixture = new() { ConcurrencyMode = SharpCoreDB.ConcurrencyMode.MultiWriter };
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);

        await _fixture.ExecuteSetupSqlAsync($"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, state TEXT)");
        await _fixture.ExecuteSetupSqlAsync($"DELETE FROM {Table}");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (1, 'open')");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (2, 'open')");
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<List<long>> IdsAsync(NpgsqlConnection connection, string sql)
    {
        List<long> ids = [];
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
        }

        return ids;
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Token);
    }

    [Fact]
    public async Task TwoWorkers_ForUpdateSkipLocked_ClaimDifferentRows_AndTheLockEndsWithTheTransaction()
    {
        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();

        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        // Worker one claims row 1; worker two asks for every open row and is handed row 2 — the claimed one is skipped.
        Assert.Equal(new long[] { 1 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE SKIP LOCKED"));
        Assert.Equal(new long[] { 2 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id FOR UPDATE SKIP LOCKED"));
        Assert.Empty(await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE SKIP LOCKED"));

        // Commit ends worker one's row locks: row 1 is free for the other worker again.
        await ExecAsync(workerOne, "COMMIT");
        Assert.Equal(new long[] { 1 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE SKIP LOCKED"));

        await ExecAsync(workerTwo, "ROLLBACK");
    }

    [Fact]
    public async Task SkipLocked_AppliesTheLimitAfterTheLocks_NotBefore()
    {
        // Issue #917, the reporter's finding 2: with rows 1 and 2 open and LIMIT 1, the second worker must be handed
        // row 2 — the scan skips the row the first worker holds and the limit is then satisfied, as PostgreSQL does.
        // The engine's own LIMIT cut the result before the lock filter ran, so the second worker got no row at all.
        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();

        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        Assert.Equal(new long[] { 1 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED"));
        Assert.Equal(new long[] { 2 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED"));

        // A session's own claim is not a lock to itself: with LIMIT 2 each worker skips only the row the *other* one
        // holds. And the claim was the row it asked for — the second worker never held row 1.
        Assert.Equal(new long[] { 2 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED"));
        Assert.Equal(new long[] { 1 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED"));

        // The offset is applied after the locks too: once the first worker commits, row 1 is skipped and the offset of
        // one lands on row 2.
        await ExecAsync(workerOne, "COMMIT");
        await ExecAsync(workerTwo, "ROLLBACK");
        await ExecAsync(workerTwo, "BEGIN");
        Assert.Equal(new long[] { 2 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id OFFSET 1 LIMIT 1 FOR UPDATE SKIP LOCKED"));
        await ExecAsync(workerTwo, "ROLLBACK");
    }

    [Fact]
    public async Task SkipLocked_WithABoundLimit_LimitsAfterTheLocks()
    {
        // Issue #917, the reporter's follow-up: batch sizes are usually parameters — `LIMIT $1` must not cut the
        // result before the locks either. It did, silently: the second worker saw no row and could conclude that the
        // queue is empty.
        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();

        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        async Task<List<long>> ClaimAsync(NpgsqlConnection connection, int batch)
        {
            List<long> ids = [];
            await using var command = new NpgsqlCommand(
                $"SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT @n FOR UPDATE SKIP LOCKED", connection);
            command.Parameters.Add(new NpgsqlParameter("n", batch));
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
            {
                ids.Add(Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
            }

            return ids;
        }

        Assert.Equal(new long[] { 1 }, await ClaimAsync(workerOne, 1));
        Assert.Equal(new long[] { 2 }, await ClaimAsync(workerTwo, 1));
        await ExecAsync(workerOne, "COMMIT");
        await ExecAsync(workerTwo, "ROLLBACK");
    }

    [Fact]
    public async Task SkipLockedInsideASubquery_SkipsTheRowsTheOtherSessionHolds()
    {
        // Issue #917, the reporter's follow-up 2: the usual one-statement claim
        // `UPDATE … WHERE id IN (SELECT … LIMIT 2 FOR UPDATE SKIP LOCKED) RETURNING id`. The engine's subquery did not
        // skip the rows another session holds, so the second worker collided with the first one's write (40001)
        // instead of taking the next free rows.
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (3, 'open')");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (4, 'open')");

        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();
        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        const string Claim =
            $"UPDATE {Table} SET state = 'claimed' WHERE id IN " +
            $"(SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED) RETURNING id";

        Assert.Equal(new long[] { 1, 2 }, await IdsAsync(workerOne, Claim));
        Assert.Equal(new long[] { 3, 4 }, await IdsAsync(workerTwo, Claim));

        // All four rows are taken now: the same claim finds nothing left.
        Assert.Empty(await IdsAsync(workerOne, Claim));

        await ExecAsync(workerOne, "ROLLBACK");
        await ExecAsync(workerTwo, "ROLLBACK");
    }

    [Fact]
    public async Task SkipLockedInsideASubquery_WithABoundLimit_SkipsTheRowsTheOtherSessionHolds()
    {
        // Issue #917, the reporter's third pass: the same one-statement claim, with the batch size bound as a
        // parameter (`LIMIT $1` — the form most clients send). The lift skipped any subquery with a placeholder, so
        // the second worker collided with the first one's write (40001) instead of taking rows 3 and 4.
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (3, 'open')");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (4, 'open')");

        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();
        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        async Task<List<long>> ClaimAsync(NpgsqlConnection connection, int batch)
        {
            List<long> ids = [];
            await using var command = new NpgsqlCommand(
                $"UPDATE {Table} SET state = 'claimed' WHERE id IN " +
                $"(SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT @n FOR UPDATE SKIP LOCKED) RETURNING id",
                connection);
            command.Parameters.Add(new NpgsqlParameter("n", batch));
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
            {
                ids.Add(Convert.ToInt64(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
            }

            return ids;
        }

        Assert.Equal(new long[] { 1, 2 }, await ClaimAsync(workerOne, 2));
        Assert.Equal(new long[] { 3, 4 }, await ClaimAsync(workerTwo, 2));
        Assert.Empty(await ClaimAsync(workerOne, 2));

        await ExecAsync(workerOne, "ROLLBACK");
        await ExecAsync(workerTwo, "ROLLBACK");
    }

    [Fact]
    public async Task SkipLockedInsideACte_SkipsTheRowsTheOtherSessionHolds()
    {
        // Issue #917, the reporter's third pass: the CTE form of the claim —
        // `WITH due AS (SELECT id … LIMIT 2 FOR UPDATE SKIP LOCKED) UPDATE jobs … FROM due WHERE jobs.id = due.id`.
        // The CTE body is lifted like the IN subquery: it runs as its own locking SELECT and the CTE becomes the
        // literal keys it chose, so the second worker takes the next free rows instead of colliding (40001).
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (3, 'open')");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (4, 'open')");

        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();
        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");

        async Task ClaimAsync(NpgsqlConnection connection, int batch)
        {
            await using var command = new NpgsqlCommand(
                $"WITH due AS (SELECT id FROM {Table} WHERE state = 'open' ORDER BY id LIMIT @n FOR UPDATE SKIP LOCKED) " +
                $"UPDATE {Table} SET state = 'claimed' FROM due WHERE {Table}.id = due.id",
                connection);
            command.Parameters.Add(new NpgsqlParameter("n", batch));
            await command.ExecuteNonQueryAsync(Token);
        }

        await ClaimAsync(workerOne, 2);
        Assert.Equal(new long[] { 1, 2 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE state = 'claimed' ORDER BY id"));

        await ClaimAsync(workerTwo, 2);   // 40001 before the CTE body was lifted
        Assert.Equal(new long[] { 3, 4 }, await IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE state = 'claimed' ORDER BY id"));

        // Nothing is free any more: lifting an empty CTE body names no row, so this claim takes nothing.
        await ClaimAsync(workerOne, 2);
        Assert.Equal(new long[] { 1, 2 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE state = 'claimed' ORDER BY id"));

        await ExecAsync(workerOne, "COMMIT");
        await ExecAsync(workerTwo, "COMMIT");
        Assert.Equal(4L, await ScalarAsync(workerOne, $"SELECT COUNT(*) FROM {Table} WHERE state = 'claimed'"));
    }

    [Fact]
    public async Task ForUpdateNowait_OnARowAnotherSessionHolds_Answers55P03()
    {
        await using var holder = await OpenAsync();
        await using var challenger = await OpenAsync();

        await ExecAsync(holder, "BEGIN");
        Assert.Equal(new long[] { 1 }, await IdsAsync(holder, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE"));

        await ExecAsync(challenger, "BEGIN");
        var error = await Assert.ThrowsAsync<PostgresException>(
            () => IdsAsync(challenger, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE NOWAIT"));
        Assert.Equal("55P03", error.SqlState);

        await ExecAsync(holder, "COMMIT");
        await ExecAsync(challenger, "ROLLBACK");
    }

    [Fact]
    public async Task TwoWorkers_ForUpdateOnDifferentRows_DoNotWaitForEachOther()
    {
        await using var workerOne = await OpenAsync();
        await using var workerTwo = await OpenAsync();

        await ExecAsync(workerOne, "BEGIN");
        await ExecAsync(workerTwo, "BEGIN");
        Assert.Equal(new long[] { 1 }, await IdsAsync(workerOne, $"SELECT id FROM {Table} WHERE id = 1 FOR UPDATE"));

        // Plain FOR UPDATE on another row: no wait for worker one's transaction.
        var second = IdsAsync(workerTwo, $"SELECT id FROM {Table} WHERE id = 2 FOR UPDATE");
        Assert.Equal(new long[] { 2 }, await second.WaitAsync(TimeSpan.FromSeconds(2), Token));

        await ExecAsync(workerOne, "COMMIT");
        await ExecAsync(workerTwo, "COMMIT");
    }

    [Fact]
    public async Task AdvisoryLocks_AnswerBesideAnOpenWriteTransaction()
    {
        await using var writer = await OpenAsync();
        await using var other = await OpenAsync();

        await ExecAsync(writer, "BEGIN");
        await ExecAsync(writer, $"UPDATE {Table} SET state = 'held' WHERE id = 1");

        // The advisory locks are not the database gate: another session's try answers at once while a writer is open.
        Assert.Equal(true, await ScalarAsync(other, "SELECT pg_try_advisory_xact_lock(7777)"));

        await ExecAsync(writer, "COMMIT");
        await ExecAsync(other, "SELECT pg_advisory_unlock_all()");
    }
}
