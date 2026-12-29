// <copyright file="PgWireSingleFileRollbackTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #1092: PostgreSQL-wire transactions must roll back inserts, updates and DDL on the single-file layout
/// exactly as they do on directory storage.
/// </summary>
public sealed class PgWireSingleFileRollbackTests
{
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Rollback_OverPostgresWire_DiscardsInsertsUpdatesAndDdl(string storageMode)
    {
        await using var fixture = new TestServerFixture { StorageMode = storageMode };
        await fixture.InitializeAsync();
        await using var server = new NpgsqlLoopbackServer(fixture);
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync();

        await ExecuteAsync(connection, "CREATE TABLE wire_rollback (a INTEGER)");
        await ExecuteAsync(connection, "INSERT INTO wire_rollback VALUES (0)");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, "INSERT INTO wire_rollback VALUES (1)", transaction);
            await ExecuteAsync(connection, "UPDATE wire_rollback SET a = a + 10 WHERE a = 0", transaction);
            await ExecuteAsync(connection, "CREATE TABLE wire_rollback_ddl (b INTEGER)", transaction);
            await transaction.RollbackAsync();
        }

        Assert.Equal([0], await QueryIntegersAsync(connection, "SELECT a FROM wire_rollback ORDER BY a"));
        var missing = await Assert.ThrowsAsync<PostgresException>(
            () => ExecuteAsync(connection, "SELECT * FROM wire_rollback_ddl"));
        Assert.Equal("42P01", missing.SqlState);

        await ExecuteAsync(connection, "BEGIN");
        await ExecuteAsync(connection, "INSERT INTO wire_rollback VALUES (2)");
        await ExecuteAsync(connection, "ROLLBACK");

        Assert.Equal([0], await QueryIntegersAsync(connection, "SELECT a FROM wire_rollback ORDER BY a"));

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(connection, "INSERT INTO wire_rollback VALUES (3)", transaction);
            await transaction.CommitAsync();
        }

        Assert.Equal([0, 3], await QueryIntegersAsync(connection, "SELECT a FROM wire_rollback ORDER BY a"));
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = transaction is null
            ? new NpgsqlCommand(sql, connection)
            : new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<int>> QueryIntegersAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        List<int> values = [];
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetInt32(0));
        }

        return values;
    }
}
