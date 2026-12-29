// <copyright file="PgWireMvccTransactionsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Npgsql;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Requirement R-CW through the PostgreSQL wire endpoint on a multi-writer database (phase 3, slice 2): a session's
/// transaction is its own handle on the MVCC store — two open transactions on different rows make progress, a reader
/// reads the committed state while a writer is open, each writer reads its own uncommitted write, and a contested row
/// is refused with the retryable SQLSTATE 40001 instead of blocking the database.
/// </summary>
public sealed class PgWireMvccTransactionsTests : IAsyncLifetime
{
    private const string Table = "cw_wire";

    private readonly TestServerFixture _fixture = new() { ConcurrencyMode = SharpCoreDB.ConcurrencyMode.MultiWriter };
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);

        await _fixture.ExecuteSetupSqlAsync($"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync($"DELETE FROM {Table}");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (1, 'seed')");
        await _fixture.ExecuteSetupSqlAsync($"INSERT INTO {Table} VALUES (2, 'seed')");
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

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Token) as string;
    }

    [Fact]
    public async Task TwoOpenTransactionsOnDifferentRows_Commit_WhileTheReaderSeesTheCommittedState()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        await using var reader = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        await ExecAsync(second, "BEGIN");
        await ExecAsync(first, $"UPDATE {Table} SET v = 'one' WHERE id = 1");
        await ExecAsync(second, $"UPDATE {Table} SET v = 'two' WHERE id = 2");

        // The reader is not blocked and sees the committed rows — never the open writers' versions.
        Assert.Equal("seed", await ScalarAsync(reader, $"SELECT v FROM {Table} WHERE id = 1"));
        Assert.Equal("seed", await ScalarAsync(reader, $"SELECT v FROM {Table} WHERE id = 2"));

        // Each writer reads its own uncommitted write inside its own transaction.
        Assert.Equal("one", await ScalarAsync(first, $"SELECT v FROM {Table} WHERE id = 1"));
        Assert.Equal("two", await ScalarAsync(second, $"SELECT v FROM {Table} WHERE id = 2"));

        await ExecAsync(first, "COMMIT");
        await ExecAsync(second, "COMMIT");

        Assert.Equal("one", await ScalarAsync(reader, $"SELECT v FROM {Table} WHERE id = 1"));
        Assert.Equal("two", await ScalarAsync(reader, $"SELECT v FROM {Table} WHERE id = 2"));
    }

    [Fact]
    public async Task CreateTable_OverExtendedProtocol_OutsideTransaction_Succeeds()
    {
        await using var connection = await OpenAsync();

        await ExecAsync(connection, "CREATE TABLE mvcc_ddl_extended (id INTEGER PRIMARY KEY, v TEXT)");
        await ExecAsync(connection, "INSERT INTO mvcc_ddl_extended VALUES (1, 'ok')");

        Assert.Equal("ok", await ScalarAsync(connection, "SELECT v FROM mvcc_ddl_extended WHERE id = 1"));
    }

    [Fact]
    public async Task CreateTable_OverSimpleQueryProtocol_OutsideTransaction_Succeeds()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            var messages = await QueryAsync(
                stream,
                "CREATE TABLE mvcc_ddl_simple (id INTEGER PRIMARY KEY, v TEXT)",
                cancellationToken);
            return messages.FirstOrDefault(static m => m.Type == (byte)'E').Payload;
        });

        Assert.Null(error);
        await using var connection = await OpenAsync();
        await ExecAsync(connection, "INSERT INTO mvcc_ddl_simple VALUES (1, 'ok')");
        Assert.Equal("ok", await ScalarAsync(connection, "SELECT v FROM mvcc_ddl_simple WHERE id = 1"));
    }

    [Fact]
    public async Task CreateTable_InsideExplicitTransaction_IsStillRefused()
    {
        await using var connection = await OpenAsync();
        await ExecAsync(connection, "BEGIN");

        var refused = await Assert.ThrowsAsync<PostgresException>(
            () => ExecAsync(connection, "CREATE TABLE mvcc_ddl_in_tx (id INTEGER PRIMARY KEY)"));
        Assert.Contains("DDL is exclusive", refused.MessageText, StringComparison.Ordinal);

        await ExecAsync(connection, "ROLLBACK");
    }

    [Fact]
    public async Task TheContestedRow_IsRefusedWithSerializationFailure40001()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        await ExecAsync(second, "BEGIN");
        await ExecAsync(first, $"UPDATE {Table} SET v = 'owner' WHERE id = 1");

        var conflict = await Assert.ThrowsAsync<PostgresException>(
            () => ExecAsync(second, $"UPDATE {Table} SET v = 'challenger' WHERE id = 1"));
        Assert.Equal("40001", conflict.SqlState);
        Assert.Contains($"{Table}.1", conflict.MessageText, StringComparison.Ordinal);

        await ExecAsync(first, "COMMIT");
        await ExecAsync(second, "ROLLBACK");
    }
}
