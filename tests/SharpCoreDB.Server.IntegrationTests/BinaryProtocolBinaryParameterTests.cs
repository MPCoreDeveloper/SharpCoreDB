// <copyright file="BinaryProtocolBinaryParameterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Bind's parameters in the binary format (format code 1), which is how Npgsql sends every typed parameter: they are
/// decoded by the type Parse gave them, not read as UTF-8 text.
/// </summary>
public sealed class BinaryProtocolBinaryParameterTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    public static TheoryData<string, int, byte[], string> Values => new()
    {
        { "i", 23, Int32(42), "42" },
        { "i", 21, Int16(7), "7" },
        { "l", 20, Int64(9_000_000_000), "9000000000" },
        { "r", 701, Float64(2.5), "2.5" },
        { "r", 700, Float32(1.25f), "1.25" },
        { "b", 16, [1], "t" },
        { "t", 25, Encoding.UTF8.GetBytes("héllo"), "héllo" },
        { "t", 1043, Encoding.UTF8.GetBytes("varchar"), "varchar" },
        { "d", 1700, Numeric(1234, 5600), "1234.56" },
        { "d", 1700, NegativeNumeric(), "-0.05" },
        { "ts", 1114, Timestamp(new DateTime(2026, 12, 16, 10, 30, 15, DateTimeKind.Unspecified)), "2026-12-16 10:30:15" },
        { "g", 2950, Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e").ToByteArray(bigEndian: true), "0f8fad5b-d9cb-469f-a165-70867728950e" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public async Task HandleBindAsync_BinaryParameter_IsDecodedByItsType(string column, int typeOid, byte[] value, string expected)
    {
        var (insert, stored) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            var inserted = await ExecuteBinaryAsync(stream, $"INSERT INTO bin_params ({column}) VALUES ($1)", typeOid, value, cancellationToken);
            var read = await QueryAsync(stream, $"SELECT {column} FROM bin_params", cancellationToken);
            return (inserted, read);
        });

        Assert.DoesNotContain(insert, static m => m.Type == (byte)'E');
        var cell = DataRowCells(Assert.Single(stored, static m => m.Type == (byte)'D'))[0];
        Assert.NotNull(cell);
        Assert.Equal(expected, Encoding.UTF8.GetString(cell), ignoreCase: true);
    }

    [Fact]
    public async Task HandleBindAsync_BinaryParameterInWhere_SelectsTheRow()
    {
        var rows = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO bin_params (i, t) VALUES (1, 'one')", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO bin_params (i, t) VALUES (2, 'two')", cancellationToken);
            return await ExecuteBinaryAsync(stream, "SELECT t FROM bin_params WHERE i = $1", 23, Int32(2), cancellationToken);
        });

        var cell = DataRowCells(Assert.Single(rows, static m => m.Type == (byte)'D'))[0];
        Assert.Equal("two", Encoding.UTF8.GetString(cell!));
    }

    [Theory]
    [InlineData(1186, 16)] // interval: not decoded
    [InlineData(0, 4)] // binary with no type to decode it by
    [InlineData(23, 3)] // an int4 that is not 4 bytes
    public async Task HandleBindAsync_BinaryParameterItCannotDecode_IsAnError(int typeOid, int length)
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            var bound = await ExecuteBinaryAsync(stream, "INSERT INTO bin_params (i) VALUES ($1)", typeOid, new byte[length], cancellationToken);
            return (bound, await QueryAsync(stream, "SELECT COUNT(*) FROM bin_params", cancellationToken));
        });

        var (bound, count) = messages;
        Assert.Contains(bound, static m => m.Type == (byte)'E');
        Assert.DoesNotContain(bound, static m => m.Type is (byte)'2' or (byte)'C'); // no BindComplete, and nothing ran
        Assert.Equal("0", Encoding.UTF8.GetString(DataRowCells(count.Single(static m => m.Type == (byte)'D'))[0]!));
    }

    [Fact]
    public async Task HandleBindAsync_TextParameter_IsStillReadAsText()
    {
        var rows = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO bin_params (i, t) VALUES (5, 'five')", cancellationToken);
            await stream.WriteAsync(ParseWithTypes("SELECT t FROM bin_params WHERE i = $1", 23), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty, "5"), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        Assert.Equal("five", Encoding.UTF8.GetString(DataRowCells(Assert.Single(rows, static m => m.Type == (byte)'D'))[0]!));
    }

    [Fact]
    public async Task HandleDescribeAsync_Statement_DescribesEveryParameterInItsType()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);

            // $1 typed int4 by the client, $2 left to the server; '$3' inside a literal is not a parameter.
            await stream.WriteAsync(ParseWithTypes("SELECT t FROM bin_params WHERE i = $1 AND t <> '$3' LIMIT $2", 23), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        var description = Assert.Single(messages, static m => m.Type == (byte)'t').Payload;
        Assert.Equal(2, BinaryPrimitives.ReadInt16BigEndian(description));
        Assert.Equal(23, BinaryPrimitives.ReadInt32BigEndian(description.AsSpan(2)));
        Assert.Equal(25, BinaryPrimitives.ReadInt32BigEndian(description.AsSpan(6)));
    }

    [Fact]
    public async Task HandleExecuteAsync_PortalNameRebound_RunsTheStatementBoundLast()
    {
        // What Npgsql sends for an INSERT and then a prepared SELECT: both use the unnamed portal, the SELECT from its
        // named statement. The portal is the SELECT's now; the INSERT must not run again.
        var (selected, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket(string.Empty, "INSERT INTO bin_params (i, t) VALUES (1, 'one')"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            _ = await ReadUntilReadyAsync(stream, cancellationToken);

            await stream.WriteAsync(ParsePacket("s1", "SELECT t FROM bin_params"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, "s1"), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var rows = await ReadUntilReadyAsync(stream, cancellationToken);
            return (rows, await QueryAsync(stream, "SELECT COUNT(*) FROM bin_params", cancellationToken));
        });

        Assert.Equal("one", Encoding.UTF8.GetString(DataRowCells(Assert.Single(selected, static m => m.Type == (byte)'D'))[0]!));
        Assert.Equal("1", Encoding.UTF8.GetString(DataRowCells(count.Single(static m => m.Type == (byte)'D'))[0]!));
    }

    private static async Task CreateTableAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS bin_params (i INTEGER, l BIGINT, r REAL, b BOOLEAN, t TEXT, d DECIMAL, ts DATETIME, g GUID)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM bin_params", cancellationToken);
    }

    /// <summary>Parses a statement with one parameter of <paramref name="typeOid"/>, binds it in binary, executes it.</summary>
    private static async Task<List<BackendMessage>> ExecuteBinaryAsync(
        NetworkStream stream, string sql, int typeOid, byte[] value, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(ParseWithTypes(sql, typeOid), cancellationToken);
        await stream.WriteAsync(BindBinary(value), cancellationToken);
        await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
        await stream.WriteAsync(SyncPacket(), cancellationToken);
        return await ReadUntilReadyAsync(stream, cancellationToken);
    }

    /// <summary>A Parse of the unnamed statement that gives its parameters' type OIDs, as Npgsql does.</summary>
    private static byte[] ParseWithTypes(string sql, params int[] typeOids)
    {
        List<byte> payload = [0, .. Encoding.UTF8.GetBytes(sql), 0, .. Int16((short)typeOids.Length)];
        foreach (var oid in typeOids)
        {
            payload.AddRange(Int32(oid));
        }

        return Message('P', payload);
    }

    /// <summary>A Bind of the unnamed portal and statement with one parameter in the binary format.</summary>
    private static byte[] BindBinary(byte[] value)
        => Message('B', [0, 0, .. Int16(1), .. Int16(1), .. Int16(1), .. Int32(value.Length), .. value, .. Int16(0)]);

    private static byte[] Message(char type, List<byte> payload)
        => [(byte)type, .. Int32(payload.Count + 4), .. payload];

    private static byte[] Int16(short value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Int64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Float32(float value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteSingleBigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Float64(double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return bytes;
    }

    /// <summary>A positive numeric of two base-10000 digits, the first before the point: 1234.56 is 1234, 5600.</summary>
    private static byte[] Numeric(short whole, short fraction)
        => [.. Int16(2), .. Int16(0), .. Int16(0), .. Int16(2), .. Int16(whole), .. Int16(fraction)];

    /// <summary>-0.05: one digit, 500, at weight -1, negative, scale 2.</summary>
    private static byte[] NegativeNumeric()
        => [.. Int16(1), .. Int16(-1), .. Int16(0x4000), .. Int16(2), .. Int16(500)];

    /// <summary>A timestamp: microseconds since 2000-01-01.</summary>
    private static byte[] Timestamp(DateTime value)
        => Int64((value - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)).Ticks / 10);
}
