// <copyright file="NpgsqlSequenceCatalogTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Sequences over the PostgreSQL wire, through Npgsql, in the shapes pgAdmin, DBeaver and DB Deck (Passenger's database
/// tool) send: <c>pg_sequences</c>, the relkind <c>S</c> rows of <c>pg_class</c>, and the join to
/// <c>pg_namespace</c> and <c>pg_sequence</c>. All three answered no rows before (issue #874 follow-up). The boolean
/// <c>cycle</c> columns are checked in <see cref="PgSequenceCatalogTests"/>: how the wire types a catalog boolean is
/// not what these tests pin.
/// </summary>
public sealed class NpgsqlSequenceCatalogTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE SEQUENCE wire_order_seq START WITH 10 INCREMENT BY 5");
        await ExecuteAsync(connection, "CREATE SEQUENCE wire_desc_seq START WITH 100 INCREMENT BY -1");
        await ExecuteAsync(connection, "CREATE SCHEMA wire_sales");
        await ExecuteAsync(connection, "CREATE SEQUENCE wire_sales.seq");
        _ = await ColumnAsync(connection, "SELECT NEXT VALUE FOR wire_order_seq");
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task PgSequences_ListsTheSequencesWithTheirDefinitionAndLastValue()
    {
        await using var connection = await OpenAsync();

        var rows = await ColumnAsync(
            connection,
            "SELECT schemaname, sequencename, data_type, start_value, increment_by, min_value, max_value, last_value " +
            "FROM pg_catalog.pg_sequences WHERE sequencename LIKE '%seq' ORDER BY schemaname, sequencename");

        Assert.Equal(
        [
            $"public|wire_desc_seq|bigint|100|-1|{long.MinValue}|100|",
            $"public|wire_order_seq|bigint|10|5|1|{long.MaxValue}|10",
            $"wire_sales|seq|bigint|1|1|1|{long.MaxValue}|",
        ], rows);
    }

    [Fact]
    public async Task PgSequences_ByParameter_AnswersTheOneSequence_AsDBeaverReadsIt()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT start_value, increment_by, last_value FROM pg_catalog.pg_sequences WHERE schemaname = @schema AND sequencename = @name",
            connection);
        command.Parameters.AddWithValue("schema", "public");
        command.Parameters.AddWithValue("name", "wire_order_seq");

        Assert.Equal(["10|5|10"], await ReadAsync(command));
    }

    [Fact]
    public async Task PgClass_ListsSequencesAsRelkindS()
    {
        await using var connection = await OpenAsync();

        var rows = await ColumnAsync(connection, "SELECT relname, relkind, relnatts FROM pg_catalog.pg_class WHERE relkind = 'S' ORDER BY relname");

        Assert.Equal(["seq|S|3", "wire_desc_seq|S|3", "wire_order_seq|S|3"], rows);
    }

    [Fact]
    public async Task ClassNamespaceSequenceJoin_GivesEachSequenceItsSchemaAndDefinition()
    {
        await using var connection = await OpenAsync();

        var rows = await ColumnAsync(
            connection,
            """
            SELECT n.nspname, c.relname, s.seqstart, s.seqincrement, s.seqcache
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_sequence s ON s.seqrelid = c.oid
            ORDER BY n.nspname, c.relname
            """);

        Assert.Equal(
        [
            "public|wire_desc_seq|100|-1|1",
            "public|wire_order_seq|10|5|1",
            "wire_sales|seq|1|1|1",
        ], rows);
    }

    [Fact]
    public async Task PgAdminSequenceList_WithoutCasts_ListsTheSchemasSequences()
    {
        await using var connection = await OpenAsync();

        // pgAdmin's sequences/nodes.sql, without the ::regclass / ::oid casts and the ACL and security-label columns.
        var rows = await ColumnAsync(
            connection,
            """
            SELECT relname AS name, pg_catalog.pg_get_userbyid(relowner) AS seqowner, des.description AS comment
            FROM pg_catalog.pg_class cl
            LEFT OUTER JOIN pg_catalog.pg_description des ON (des.objoid = cl.oid)
            WHERE relkind = 'S' AND relnamespace = (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname = 'wire_sales')
            ORDER BY relname
            """);

        Assert.Equal(["seq|admin|"], rows);
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<List<string>> ColumnAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await ReadAsync(command);
    }

    /// <summary>Each row's values joined by <c>|</c>, as invariant text.</summary>
    private static async Task<List<string>> ReadAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync(Token);
        List<string> rows = [];
        while (await reader.ReadAsync(Token))
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}
