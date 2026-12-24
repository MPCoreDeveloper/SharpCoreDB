// <copyright file="NpgsqlResultColumnTypesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The type of a result column over the PostgreSQL wire, through Npgsql, on both storage layouts: it comes from the
/// schema, not from the first row's value, so DECIMAL is numeric, DATETIME timestamp, GUID uuid and BLOB bytea whether
/// the first value is NULL or the result is empty, and Describe and Execute agree.
/// </summary>
public sealed class NpgsqlResultColumnTypesTests
{
    private const string Directory = "Directory";
    private const string SingleFile = "SingleFile";
    private const string Guid1 = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Select_FirstRowNullAndEmptyResult_ColumnsKeepTheirSchemaTypes(string mode)
    {
        await using var fixture = new TestServerFixture { StorageMode = mode };
        await fixture.InitializeAsync();
        await using var server = new NpgsqlLoopbackServer(fixture);
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(Token);
        await ExecuteAsync(connection, "CREATE TABLE typed (id INTEGER PRIMARY KEY, price DECIMAL, at DATETIME, tag ULID, ref GUID, data BLOB, big LONG, ratio REAL)");
        await ExecuteAsync(connection, "INSERT INTO typed (id) VALUES (1)");
        await ExecuteAsync(connection,
            $"INSERT INTO typed (id, price, at, tag, ref, data, big, ratio) VALUES (2, 123.45, '2026-03-04 05:06:07', '01ARZ3NDEKTSV4RRFFQ69G5FAV', '{Guid1}', '\\x0102ff'::bytea, 9000000000, 1.5)");

        // First row all NULL: the columns are typed by the schema, not by that row.
        await AssertTypesAsync(connection, "SELECT id, price, at, tag, ref, data, big, ratio FROM typed ORDER BY id");

        // The same columns with no rows at all.
        await using (var empty = new NpgsqlCommand("SELECT id, price, at, tag, ref, data, big, ratio FROM typed WHERE id > 99", connection))
        await using (var reader = await empty.ExecuteReaderAsync(Token))
        {
            AssertSchemaTypes(reader);
            Assert.False(await reader.ReadAsync(Token));
        }

        // The values round-trip after the NULL row.
        await using var command = new NpgsqlCommand("SELECT id, price, at, tag, ref, data, big, ratio FROM typed ORDER BY id", connection);
        await using var rows = await command.ExecuteReaderAsync(Token);
        Assert.True(await rows.ReadAsync(Token));
        for (var i = 1; i < 8; i++)
        {
            Assert.True(rows.IsDBNull(i));
        }

        Assert.True(await rows.ReadAsync(Token));
        Assert.Equal(123.45m, rows.GetDecimal(1));
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), rows.GetDateTime(2));
        Assert.Equal("01ARZ3NDEKTSV4RRFFQ69G5FAV", rows.GetString(3), ignoreCase: true);
        Assert.Equal(Guid.Parse(Guid1), rows.GetGuid(4));
        Assert.Equal(new byte[] { 1, 2, 0xff }, (byte[])rows.GetValue(5));
        Assert.Equal(9000000000L, rows.GetInt64(6));
        Assert.Equal(1.5, rows.GetDouble(7));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Select_PreparedStatementWithParameter_DescribeAndExecuteAgree(string mode)
    {
        await using var fixture = new TestServerFixture { StorageMode = mode };
        await fixture.InitializeAsync();
        await using var server = new NpgsqlLoopbackServer(fixture);
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(Token);
        await ExecuteAsync(connection, "CREATE TABLE typed (id INTEGER PRIMARY KEY, price DECIMAL, at DATETIME, ref GUID, data BLOB)");
        await ExecuteAsync(connection, "INSERT INTO typed (id) VALUES (1)");
        await ExecuteAsync(connection, $"INSERT INTO typed (id, price, at, ref, data) VALUES (2, -0.0075, '2026-03-04 05:06:07', '{Guid1}', '\\x0102ff'::bytea)");

        await using var command = new NpgsqlCommand("SELECT price, at, ref, data FROM typed WHERE id >= @id ORDER BY id", connection);
        command.Parameters.AddWithValue("id", 1);
        await command.PrepareAsync(Token);
        for (var run = 0; run < 2; run++)
        {
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.Equal(typeof(decimal), reader.GetFieldType(0));
            Assert.Equal(typeof(DateTime), reader.GetFieldType(1));
            Assert.Equal(typeof(Guid), reader.GetFieldType(2));
            Assert.Equal(typeof(byte[]), reader.GetFieldType(3));
            Assert.True(await reader.ReadAsync(Token));
            Assert.True(reader.IsDBNull(0));
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(-0.0075m, reader.GetDecimal(0));
            Assert.Equal(Guid.Parse(Guid1), reader.GetGuid(2));
        }
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Select_DecimalValues_RoundTripInBinaryNumeric(string mode)
    {
        await using var fixture = new TestServerFixture { StorageMode = mode };
        await fixture.InitializeAsync();
        await using var server = new NpgsqlLoopbackServer(fixture);
        await using var connection = new NpgsqlConnection(server.ConnectionString);
        await connection.OpenAsync(Token);
        await ExecuteAsync(connection, "CREATE TABLE amounts (id INTEGER PRIMARY KEY, v DECIMAL)");
        decimal[] values = [0m, 1m, -1m, 0.5m, 12345678.9012m, -0.0001m, 10000m, 100000000.01m, 79228162514264337593543950335m];
        for (var i = 0; i < values.Length; i++)
        {
            await ExecuteAsync(connection, string.Create(CultureInfo.InvariantCulture, $"INSERT INTO amounts (id, v) VALUES ({i}, {values[i]})"));
        }

        await using var command = new NpgsqlCommand("SELECT v FROM amounts ORDER BY id", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        foreach (var expected in values)
        {
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(expected, reader.GetDecimal(0));
        }
    }

    private static async Task AssertTypesAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        AssertSchemaTypes(reader);
    }

    private static void AssertSchemaTypes(NpgsqlDataReader reader)
    {
        Assert.Equal(typeof(int), reader.GetFieldType(0));
        Assert.Equal(typeof(decimal), reader.GetFieldType(1));
        Assert.Equal("numeric", reader.GetDataTypeName(1));
        Assert.Equal(typeof(DateTime), reader.GetFieldType(2));
        Assert.Equal("timestamp without time zone", reader.GetDataTypeName(2));
        Assert.Equal(typeof(string), reader.GetFieldType(3)); // a ULID is text, as information_schema.columns reports it
        Assert.Equal(typeof(Guid), reader.GetFieldType(4));
        Assert.Equal("uuid", reader.GetDataTypeName(4));
        Assert.Equal(typeof(byte[]), reader.GetFieldType(5));
        Assert.Equal("bytea", reader.GetDataTypeName(5));
        Assert.Equal(typeof(long), reader.GetFieldType(6));
        Assert.Equal(typeof(double), reader.GetFieldType(7));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }
}
