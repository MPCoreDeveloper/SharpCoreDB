// <copyright file="NpgsqlInformationSchemaSchemaTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// <c>information_schema</c> over the PostgreSQL wire, through Npgsql, in the shapes DBeaver, DataGrip and DB Deck send:
/// a schema-qualified table is listed in its schema under its local name, a parameterised schema/table filter finds
/// it, and <c>schemata</c> lists every created or implied schema. <c>columns</c> listed it in <c>public</c> under
/// <c>sales.orders</c>, and <c>schemata</c> listed only the built-in schemas.
/// </summary>
public sealed class NpgsqlInformationSchemaSchemaTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE SCHEMA wire_is_archive");
        await ExecuteAsync(connection, "CREATE TABLE wire_is_sales.orders (id INTEGER PRIMARY KEY, amount INTEGER)");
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
    public async Task Columns_ByParameterisedSchemaAndTable_ListTheSchemaQualifiedTablesColumns()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_schema, table_name, column_name, data_type FROM information_schema.columns "
            + "WHERE table_schema = @schema AND table_name = @table ORDER BY ordinal_position",
            connection);
        command.Parameters.AddWithValue("schema", "wire_is_sales");
        command.Parameters.AddWithValue("table", "orders");

        Assert.Equal(
            ["wire_is_sales|orders|id|integer", "wire_is_sales|orders|amount|integer"],
            await ReadAsync(command));
    }

    [Fact]
    public async Task Columns_NeverNameATableByItsWholeRegisteredName()
    {
        await using var connection = await OpenAsync();

        var rows = await ColumnAsync(connection, "SELECT table_schema, table_name FROM information_schema.columns WHERE table_name LIKE '%orders'");

        Assert.Equal(["wire_is_sales|orders", "wire_is_sales|orders"], rows);
    }

    [Fact]
    public async Task Schemata_ListsTheCreatedAndTheImpliedSchema_InTheSessionDatabase()
    {
        await using var connection = await OpenAsync();
        var database = Assert.Single(await ColumnAsync(connection, "SELECT current_database()"));

        var rows = await ColumnAsync(
            connection,
            "SELECT catalog_name, schema_name FROM information_schema.schemata WHERE schema_name LIKE 'wire_is_%' ORDER BY schema_name");

        Assert.Equal([$"{database}|wire_is_archive", $"{database}|wire_is_sales"], rows);
        Assert.Contains("public", await ColumnAsync(connection, "SELECT schema_name FROM information_schema.schemata"));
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
