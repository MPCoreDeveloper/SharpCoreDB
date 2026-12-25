// <copyright file="PgWireWithReturningTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #917, the reporter's third real-server pass: a <c>WITH … UPDATE … RETURNING</c> broke the connection.
/// Describe answered NoData for it — <c>PgWireSql.ReturnsRows</c> only counted a statement that *starts* with
/// INSERT/UPDATE/DELETE, and a CTE's update starts with WITH — while Execute ran it as a row-returning statement and
/// sent DataRows. Npgsql aborted with "Received unexpected backend message DataRow", and in autocommit the update had
/// already been kept: the caller got no ids and the rows were marked as taken. Each RETURNING form runs through
/// Npgsql here, on both concurrency modes, as the reporter asked.
/// </summary>
public sealed class PgWireWithReturningTests
{
    private const string ClaimWithoutLock =
        "WITH due AS (SELECT id FROM jobs WHERE state = 'open' ORDER BY id LIMIT 2) " +
        "UPDATE jobs SET state = 'r' FROM due WHERE jobs.id = due.id RETURNING jobs.id";

    private const string ClaimWithSkipLocked =
        "WITH due AS (SELECT id FROM jobs WHERE state = 'open' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED) " +
        "UPDATE jobs SET state = 'r' FROM due WHERE jobs.id = due.id RETURNING jobs.id";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(SharpCoreDB.ConcurrencyMode.SingleWriter)]
    [InlineData(SharpCoreDB.ConcurrencyMode.MultiWriter)]
    public async Task WithUpdateFrom_Returning_ReturnsTheUpdatedIds_AndLeavesTheConnectionAlive(
        SharpCoreDB.ConcurrencyMode mode)
    {
        await using var server = await JobServer.StartAsync(mode);

        await using var connection = await server.OpenAsync();
        Assert.Equal(new long[] { 1, 2 }, await server.IdsAsync(connection, ClaimWithoutLock));
        Assert.Equal(new long[] { 3, 4 }, await server.IdsAsync(connection, ClaimWithoutLock));
        Assert.Empty(await server.IdsAsync(connection, ClaimWithoutLock));

        // The connection is still in sync after the row-returning writes: the next statement answers normally.
        Assert.Equal(1, await server.ScalarAsync(connection, "SELECT 1"));
    }

    [Theory]
    [InlineData(SharpCoreDB.ConcurrencyMode.SingleWriter)]
    [InlineData(SharpCoreDB.ConcurrencyMode.MultiWriter)]
    public async Task WithUpdateFrom_Returning_WithASkipLockedCte_ReturnsTheUpdatedIds(
        SharpCoreDB.ConcurrencyMode mode)
    {
        await using var server = await JobServer.StartAsync(mode);

        await using var connection = await server.OpenAsync();
        Assert.Equal(new long[] { 1, 2 }, await server.IdsAsync(connection, ClaimWithSkipLocked));
        Assert.Equal(new long[] { 3, 4 }, await server.IdsAsync(connection, ClaimWithSkipLocked));
        Assert.Empty(await server.IdsAsync(connection, ClaimWithSkipLocked));
        Assert.Equal(1, await server.ScalarAsync(connection, "SELECT 1"));
    }

    [Theory]
    [InlineData(SharpCoreDB.ConcurrencyMode.SingleWriter)]
    [InlineData(SharpCoreDB.ConcurrencyMode.MultiWriter)]
    public async Task WithUpdateFrom_Returning_InATransaction_ReturnsTheRows_AndTheCommitKeepsThem(
        SharpCoreDB.ConcurrencyMode mode)
    {
        await using var server = await JobServer.StartAsync(mode);

        await using var connection = await server.OpenAsync();
        await server.ExecAsync(connection, "BEGIN");
        Assert.Equal(new long[] { 1, 2 }, await server.IdsAsync(connection, ClaimWithoutLock));
        await server.ExecAsync(connection, "COMMIT");

        // The two rows the transaction took are 'r' now, and the other two are still open for the next claim.
        Assert.Equal(2L, await server.ScalarAsync(connection, "SELECT COUNT(*) FROM jobs WHERE state = 'r'"));
        Assert.Equal(new long[] { 3, 4 }, await server.IdsAsync(connection, ClaimWithoutLock));
    }

    /// <summary>A fixture, its loopback endpoint and a <c>jobs</c> table with rows 1-4, open.</summary>
    private sealed class JobServer : IAsyncDisposable
    {
        private readonly TestServerFixture _fixture;
        private readonly NpgsqlLoopbackServer _server;

        private JobServer(TestServerFixture fixture, NpgsqlLoopbackServer server)
        {
            _fixture = fixture;
            _server = server;
        }

        public static async Task<JobServer> StartAsync(SharpCoreDB.ConcurrencyMode mode)
        {
            var fixture = new TestServerFixture { ConcurrencyMode = mode };
            await fixture.InitializeAsync();
            await fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS jobs (id INTEGER PRIMARY KEY, state TEXT)");
            await fixture.ExecuteSetupSqlAsync("DELETE FROM jobs");
            foreach (var id in new[] { 1, 2, 3, 4 })
            {
                await fixture.ExecuteSetupSqlAsync($"INSERT INTO jobs VALUES ({id}, 'open')");
            }

            return new JobServer(fixture, new NpgsqlLoopbackServer(fixture));
        }

        public async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(_server.ConnectionString);
            await connection.OpenAsync(Token);
            return connection;
        }

        public async Task ExecAsync(NpgsqlConnection connection, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Token);
        }

        public async Task<List<long>> IdsAsync(NpgsqlConnection connection, string sql)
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

        public async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync(Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            await _fixture.DisposeAsync();
        }
    }
}
