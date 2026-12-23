// <copyright file="NpgsqlTypedCatalogTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Text;
using Npgsql;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A catalog query's columns arrive in the types PostgreSQL gives them, not all as text: <c>pg_class.oid</c> an oid,
/// <c>relnatts</c> and <c>attnum</c> int2, <c>relhasindex</c>, <c>attnotnull</c> and <c>indisprimary</c> bool,
/// <c>relkind</c> "char", <c>indkey</c> int2vector, <c>conkey</c> int2[]; an information_schema column the base type of
/// its domain (<c>ordinal_position</c> int4, <c>is_nullable</c> varchar, <c>table_name</c> name); and an expression
/// its result type (<c>count(*)</c> int8, a comparison bool). Npgsql reads each with its typed getter, through the
/// extended protocol in binary (parameterised and prepared alike), and the simple protocol sends the same types as
/// PostgreSQL's text. Before this, every column was described as text, so <c>GetBoolean</c> threw.
/// </summary>
public sealed class NpgsqlTypedCatalogTests : IAsyncLifetime
{
    private const string PgClassOrders =
        "SELECT c.oid, c.relname, c.relnatts, c.relhasindex, c.relkind FROM pg_catalog.pg_class c WHERE c.relname = 'typed_orders'";

    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS typed_customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS typed_orders (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES typed_customers(id), total REAL)");
        await ExecuteAsync(connection, "CREATE INDEX IF NOT EXISTS ix_typed_orders_customer ON typed_orders (customer_id)");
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
    public async Task PgClass_ExtendedProtocol_DescribesAndSendsEachColumnInItsType()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(PgClassOrders, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.Equal(["oid", "name", "smallint", "boolean", "char"], Enumerable.Range(0, 5).Select(reader.GetDataTypeName));
        Assert.Equal([typeof(uint), typeof(string), typeof(short), typeof(bool), typeof(char)], Enumerable.Range(0, 5).Select(reader.GetFieldType));
        Assert.True(await reader.ReadAsync(Token));
        Assert.True(reader.GetFieldValue<uint>(0) >= 16384u);
        Assert.Equal("typed_orders", reader.GetString(1));
        Assert.Equal((short)3, reader.GetInt16(2));
        Assert.True(reader.GetBoolean(3));
        Assert.Equal('r', reader.GetChar(4));
    }

    [Fact]
    public async Task PgAttribute_Parameterised_ReadsAttnumAsInt16AndAttnotnullAsBoolean()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT a.attname, a.attnum, a.attnotnull, a.atttypid FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid "
            + "WHERE c.relname = @table AND a.attnum > 0 ORDER BY a.attnum", connection);
        command.Parameters.AddWithValue("table", "typed_customers");
        await using var reader = await command.ExecuteReaderAsync(Token);

        var rows = new List<(string Name, short Number, bool NotNull, uint Type)>();
        while (await reader.ReadAsync(Token))
        {
            rows.Add((reader.GetString(0), reader.GetInt16(1), reader.GetBoolean(2), reader.GetFieldValue<uint>(3)));
        }

        Assert.Equal([("id", (short)1, true, 23u), ("name", (short)2, true, 25u)], rows);
    }

    [Fact]
    public async Task PgIndex_Prepared_ReadsIndkeyAsInt16ArrayAndFlagsAsBoolean()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT i.indisprimary, i.indisunique, i.indnatts, i.indkey FROM pg_index i JOIN pg_class t ON t.oid = i.indrelid "
            + "JOIN pg_class x ON x.oid = i.indexrelid WHERE t.relname = @table ORDER BY i.indisprimary DESC", connection);
        command.Parameters.AddWithValue("table", "typed_orders");
        await command.PrepareAsync(Token);

        for (var run = 0; run < 2; run++)
        {
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.Equal("int2vector", reader.GetDataTypeName(3));
            var rows = new List<string>();
            while (await reader.ReadAsync(Token))
            {
                rows.Add($"{reader.GetBoolean(0)}|{reader.GetBoolean(1)}|{reader.GetInt16(2)}|{string.Join(',', reader.GetFieldValue<short[]>(3))}");
            }

            Assert.Contains("False|False|1|2", rows);
        }
    }

    [Fact]
    public async Task PgConstraint_ReadsConkeyAsInt16ArrayAndContypeAsChar()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT k.contype, k.conkey, k.confkey FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid "
            + "WHERE c.relname = 'typed_orders' AND k.contype = 'f'", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal('f', reader.GetChar(0));
        Assert.Equal([(short)2], reader.GetFieldValue<short[]>(1));
        Assert.Equal([(short)1], reader.GetFieldValue<short[]>(2));
    }

    [Fact]
    public async Task InformationSchemaColumns_ReadsDomainsAsTheirBaseTypes()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name, column_name, ordinal_position, is_nullable FROM information_schema.columns "
            + "WHERE table_name = @table ORDER BY ordinal_position", connection);
        command.Parameters.AddWithValue("table", "typed_orders");
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.Equal(["name", "name", "integer", "character varying"], Enumerable.Range(0, 4).Select(reader.GetDataTypeName));
        var rows = new List<string>();
        while (await reader.ReadAsync(Token))
        {
            rows.Add($"{reader.GetString(1)}|{reader.GetInt32(2)}|{reader.GetString(3)}");
        }

        Assert.Equal(["id|1|NO", "customer_id|2|YES", "total|3|YES"], rows);
    }

    [Fact]
    public async Task Expressions_KnownResultTypes_AreTyped_AndUnknownOnesStayText()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*), c.relkind = 'r' AS is_table, CASE WHEN c.relhasindex THEN TRUE ELSE FALSE END, "
            + "CAST(c.relnatts AS integer), c.relname || '!' FROM pg_class c WHERE c.relname = 'typed_orders' GROUP BY c.relkind, c.relhasindex, c.relnatts, c.relname", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.Equal(["bigint", "boolean", "boolean", "integer", "text"], Enumerable.Range(0, 5).Select(reader.GetDataTypeName));
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
        Assert.Equal(3, reader.GetInt32(3));
        Assert.Equal("typed_orders!", reader.GetString(4));
    }

    [Fact]
    public async Task SessionFunctions_CurrentSchemaAndDatabase_AreNames()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_database(), current_schema()", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.Equal(["name", "name"], Enumerable.Range(0, 2).Select(reader.GetDataTypeName));
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal("public", reader.GetString(1));
    }

    [Fact]
    public async Task SimpleQuery_PgClass_DescribesTypesAndSendsPostgreSqlText()
    {
        var (fields, cells) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            var messages = await QueryAsync(stream, PgClassOrders, cancellationToken);
            return (RowDescriptionFields(messages.Single(static m => m.Type == (byte)'T')),
                DataRowCells(messages.Single(static m => m.Type == (byte)'D')));
        });

        Assert.Equal([26, 19, 21, 16, 18], fields.Select(static f => f.TypeOid));
        Assert.All(fields, static f => Assert.Equal(0, f.Format));
        Assert.Equal(["typed_orders", "3", "t", "r"], cells.Skip(1).Select(static c => Encoding.UTF8.GetString(c!)));
    }

    [Fact]
    public async Task ExtendedQuery_BinaryResults_EncodesOidInt2BoolAndCharAsPostgreSqlSendsThem()
    {
        var (fields, cells) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket(string.Empty, PgClassOrders), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty, [1]), cancellationToken);
            await stream.WriteAsync(DescribePacket('P', string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return (RowDescriptionFields(messages.Single(static m => m.Type == (byte)'T')),
                DataRowCells(messages.Single(static m => m.Type == (byte)'D')));
        });

        Assert.Equal([26, 19, 21, 16, 18], fields.Select(static f => f.TypeOid));
        Assert.All(fields, static f => Assert.Equal(1, f.Format));
        Assert.Equal(4, cells[0]!.Length);
        Assert.Equal("typed_orders", Encoding.UTF8.GetString(cells[1]!));
        Assert.Equal((short)3, BinaryPrimitives.ReadInt16BigEndian(cells[2]));
        Assert.Equal([1], cells[3]);
        Assert.Equal([(byte)'r'], cells[4]);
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
}
