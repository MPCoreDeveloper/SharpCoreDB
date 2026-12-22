// <copyright file="NpgsqlClientToolTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// What a PostgreSQL database tool sends over the wire, through Npgsql, as DB Deck (Passenger's database tool),
/// pgAdmin and DBeaver send it: the database list, the run-time settings it sets and shows, read-only connections and
/// transactions, schema-qualified names, row locks before an edit, values whose type the server infers, writes that
/// return rows, and query plans.
/// </summary>
public sealed class NpgsqlClientToolTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS tool_rows (id INTEGER PRIMARY KEY, note TEXT, amount REAL)");
        await ExecuteAsync(connection, "DELETE FROM tool_rows");
        await ExecuteAsync(connection, "INSERT INTO tool_rows VALUES (1, 'one', 1.5)");
        await ExecuteAsync(connection, "INSERT INTO tool_rows VALUES (2, 'two', 2.5)");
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
    public async Task PgDatabase_ListsTheSessionsDatabaseInTheSelectedColumn()
    {
        await using var connection = await OpenAsync();

        var names = await ColumnAsync(connection, "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn ORDER BY 1");

        Assert.Equal(["testdb"], names);
    }

    [Fact]
    public async Task Set_AcceptsWhatAClientSends_AndShowReadsItBack()
    {
        await using var connection = await OpenAsync();

        await ExecuteAsync(connection, "SET standard_conforming_strings = on");
        await ExecuteAsync(connection, "SET search_path TO public");
        await ExecuteAsync(connection, "SET statement_timeout = 0");
        await ExecuteAsync(connection, "SET extra_float_digits = -1");
        await ExecuteAsync(connection, "SET SESSION application_name = 'db deck'");

        Assert.Equal(["public"], await ColumnAsync(connection, "SHOW search_path"));
        Assert.Equal(["-1"], await ColumnAsync(connection, "SHOW extra_float_digits"));
        Assert.Equal(["db deck"], await ColumnAsync(connection, "SHOW application_name"));
        Assert.Equal(["on"], await ColumnAsync(connection, "SHOW standard_conforming_strings"));
        Assert.Equal(["16.0"], await ColumnAsync(connection, "SHOW server_version"));

        await ExecuteAsync(connection, "RESET search_path");
        Assert.Equal(["\"$user\", public"], await ColumnAsync(connection, "SHOW search_path"));
    }

    [Theory]
    [InlineData("SET standard_conforming_strings = off", "0A000")]
    [InlineData("SET client_encoding = 'LATIN1'", "0A000")]
    [InlineData("SET TimeZone = 'Australia/Sydney'", "0A000")]
    [InlineData("SET server_version = '9.6'", "55P02")]
    [InlineData("SET no_such_setting = 1", "42704")]
    [InlineData("SHOW no_such_setting", "42704")]
    public async Task Set_RefusesWhatTheServerCannotHonour(string sql, string sqlState)
    {
        await using var connection = await OpenAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));

        Assert.Equal(sqlState, error.SqlState);
        Assert.Equal(["1"], await ColumnAsync(connection, "SELECT 1"));
    }

    [Fact]
    public async Task DiscardAll_ResetsTheSettings()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "SET search_path TO public");

        await ExecuteAsync(connection, "DISCARD ALL");

        Assert.Equal(["\"$user\", public"], await ColumnAsync(connection, "SHOW search_path"));
    }

    [Fact]
    public async Task ReadOnlyConnection_RefusesWrites_AndStillReads()
    {
        // DB Deck opens its read-only connections so, and relies on the server to hold them read-only.
        await using var connection = await OpenAsync("-c default_transaction_read_only=on");

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "INSERT INTO tool_rows VALUES (9, 'nine', 9.5)"));

        Assert.Equal("25006", error.SqlState);
        Assert.Contains("cannot execute INSERT in a read-only transaction", error.MessageText, StringComparison.Ordinal);
        Assert.Equal(["on"], await ColumnAsync(connection, "SHOW transaction_read_only"));
        Assert.Equal(["1", "2"], await ColumnAsync(connection, "SELECT id FROM tool_rows ORDER BY id"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "UPDATE tool_rows SET note = 'x'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "CREATE TABLE refused (id INTEGER)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "SELECT * FROM tool_rows FOR UPDATE"));

        await using var writer = await OpenAsync();
        Assert.Equal(["1", "2"], await ColumnAsync(writer, "SELECT id FROM tool_rows ORDER BY id"));
    }

    [Fact]
    public async Task BeginReadOnly_RefusesWritesUntilTheTransactionEnds()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "BEGIN READ ONLY");

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM tool_rows"));
        await ExecuteAsync(connection, "ROLLBACK");

        Assert.Equal("25006", error.SqlState);
        await ExecuteAsync(connection, "UPDATE tool_rows SET note = 'written' WHERE id = 1");
        Assert.Equal(["written"], await ColumnAsync(connection, "SELECT note FROM tool_rows WHERE id = 1"));
    }

    [Fact]
    public async Task SetTransactionReadOnly_HoldsTheOpenTransactionOnly()
    {
        await using var connection = await OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            await ExecuteAsync(connection, "SET TRANSACTION READ ONLY");
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "DELETE FROM tool_rows"));
            Assert.Equal("25006", error.SqlState);
            await transaction.RollbackAsync(Token);
        }

        await ExecuteAsync(connection, "DELETE FROM tool_rows WHERE id = 2");
        Assert.Equal(["1"], await ColumnAsync(connection, "SELECT id FROM tool_rows ORDER BY id"));
    }

    [Theory]
    [InlineData("SELECT id FROM \"public\".\"tool_rows\" ORDER BY id")]
    [InlineData("SELECT id FROM public.tool_rows ORDER BY id")]
    [InlineData("SELECT t.id FROM public.tool_rows t ORDER BY t.id")]
    public async Task PublicQualifiedNames_NameTheTable(string sql)
    {
        await using var connection = await OpenAsync();

        Assert.Equal(["1", "2"], await ColumnAsync(connection, sql));
    }

    [Fact]
    public async Task PublicQualifiedNames_AreLeftAloneInStringsAndQuotedNames()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "UPDATE \"public\".\"tool_rows\" SET note = 'public.tool_rows' WHERE id = 1");

        Assert.Equal(["public.tool_rows"], await ColumnAsync(connection, "SELECT note FROM tool_rows WHERE id = 1"));
    }

    [Fact]
    public async Task ForUpdate_ReadsTheRowItLocks_AsAnEditBeforeItsWrite()
    {
        // DB Deck's save: the row as read, locked, then written, in one transaction.
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Token);
        await using (var locked = new NpgsqlCommand("SELECT * FROM \"public\".\"tool_rows\" WHERE \"id\"=@k0 FOR UPDATE", connection, transaction))
        {
            locked.Parameters.AddWithValue("k0", 2);
            await using var reader = await locked.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal("two", reader.GetString(reader.GetOrdinal("note")));
            Assert.False(await reader.ReadAsync(Token));
        }

        await using (var update = new NpgsqlCommand("UPDATE \"public\".\"tool_rows\" SET \"note\"=@v0 WHERE \"id\"=@k0", connection, transaction))
        {
            update.Parameters.AddWithValue("v0", "edited");
            update.Parameters.AddWithValue("k0", 2);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(Token));
        }

        await transaction.CommitAsync(Token);
        Assert.Equal(["edited"], await ColumnAsync(connection, "SELECT note FROM tool_rows WHERE id = 2 FOR SHARE"));
    }

    [Fact]
    public async Task UnknownTypedParameters_AreReadAsTheirColumnsType()
    {
        // DB Deck sends every edited value as text the server reads as a literal of the column's type.
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("UPDATE tool_rows SET amount=@v0, note=@v1 WHERE id=@k0", connection);
        command.Parameters.Add(new NpgsqlParameter("v0", NpgsqlDbType.Unknown) { Value = "12.5" });
        command.Parameters.Add(new NpgsqlParameter("v1", NpgsqlDbType.Unknown) { Value = "typed" });
        command.Parameters.Add(new NpgsqlParameter("k0", NpgsqlDbType.Unknown) { Value = "1" });

        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
        Assert.Equal(["12.5|typed"], await ColumnAsync(connection, "SELECT amount, note FROM tool_rows WHERE id = 1"));
    }

    [Fact]
    public async Task InsertReturning_ReturnsTheRowsItWrote()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO tool_rows (id, note) VALUES (@id, 'new') RETURNING id, note", connection);
        command.Parameters.AddWithValue("id", 7);

        await using (var reader = await command.ExecuteReaderAsync(Token))
        {
            Assert.Equal(["id", "note"], Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(7, Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("new", reader.GetString(1));
            Assert.False(await reader.ReadAsync(Token));
        }

        Assert.Equal(["1", "2", "7"], await ColumnAsync(connection, "SELECT id FROM tool_rows ORDER BY id"));
    }

    [Fact]
    public async Task UpdateReturning_InARolledBackTransaction_IsUndone()
    {
        // Describe reads RETURNING's columns from the table: the write runs once, at Execute, in its transaction.
        await using var connection = await OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync(Token))
        {
            await using var command = new NpgsqlCommand("UPDATE tool_rows SET note = 'gone' WHERE id = 1 RETURNING note", connection, transaction);
            Assert.Equal("gone", await command.ExecuteScalarAsync(Token));
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(["one"], await ColumnAsync(connection, "SELECT note FROM tool_rows WHERE id = 1"));
    }

    [Fact]
    public async Task Explain_AnswersAPlanAndKeepsTheConnection()
    {
        await using var connection = await OpenAsync();

        var text = await ColumnAsync(connection, "EXPLAIN SELECT * FROM tool_rows WHERE amount > 1 ORDER BY id");
        var json = await ColumnAsync(connection, "EXPLAIN (FORMAT JSON) SELECT * FROM public.tool_rows WHERE amount > 1");

        Assert.Equal("Sort", text[0]);
        Assert.Contains(text, line => line.Contains("Seq Scan on tool_rows", StringComparison.Ordinal));
        Assert.Contains(text, line => line.Contains("Filter: amount > 1", StringComparison.Ordinal));
        using var plan = JsonDocument.Parse(Assert.Single(json));
        var root = plan.RootElement[0].GetProperty("Plan");
        Assert.Equal("Seq Scan", root.GetProperty("Node Type").GetString());
        Assert.Equal("tool_rows", root.GetProperty("Relation Name").GetString());
        Assert.Equal("amount > 1", root.GetProperty("Filter").GetString());
        Assert.Equal(["1"], await ColumnAsync(connection, "SELECT 1"));
    }

    [Theory]
    [InlineData("EXPLAIN ANALYZE SELECT * FROM tool_rows")]
    [InlineData("EXPLAIN (FORMAT YAML) SELECT * FROM tool_rows")]
    public async Task Explain_RefusesWhatItCannotAnswer(string sql)
    {
        await using var connection = await OpenAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => ColumnAsync(connection, sql));

        Assert.Equal("0A000", error.SqlState);
        Assert.Equal(["1"], await ColumnAsync(connection, "SELECT 1"));
    }

    [Fact]
    public async Task With_IsDescribedBeforeItsRowsAreSent()
    {
        await using var connection = await OpenAsync();

        Assert.Equal(["2"], await ColumnAsync(connection, "WITH big AS (SELECT id FROM tool_rows WHERE amount > 2) SELECT id FROM big"));
    }

    private async Task<NpgsqlConnection> OpenAsync(string? options = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(_server!.ConnectionString);
        if (options is not null)
        {
            builder.Options = options;
        }

        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Each row's values joined by <c>|</c>, as invariant text.</summary>
    private static async Task<List<string>> ColumnAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        List<string> rows = [];
        while (await reader.ReadAsync(Token))
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}
