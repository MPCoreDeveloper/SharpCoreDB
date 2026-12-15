// <copyright file="BinaryProtocolResultFormatTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Each result column is sent in the format Bind asked for (none: all text; one code: every column; one per column),
/// the portal's RowDescription says which, and a value is encoded as its column's type is written in that format:
/// binary as PostgreSQL's send functions write it, text as its output functions do (a bool <c>t</c> or <c>f</c>,
/// numbers in the invariant culture). Npgsql asks for binary results, so a float8 sent as text was misread.
/// </summary>
public sealed class BinaryProtocolResultFormatTests : IAsyncLifetime
{
    private const string Select = "SELECT id, total, big, flag, note, missing FROM formats";

    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleExecuteAsync_BindAsksBinaryForEveryColumn_ShouldSendEachTypeInBinary()
    {
        var (fields, cells) = await RunAsync([1]);

        Assert.Equal([23, 701, 20, 16, 25], fields.Take(5).Select(static f => f.TypeOid));
        Assert.All(fields, static f => Assert.Equal(1, f.Format));
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(cells[0]));
        Assert.Equal(150.5, BinaryPrimitives.ReadDoubleBigEndian(cells[1]));
        Assert.Equal(5_000_000_000L, BinaryPrimitives.ReadInt64BigEndian(cells[2]));
        Assert.Equal([1], cells[3]);
        Assert.Equal("x", Encoding.UTF8.GetString(cells[4]!));
        Assert.Null(cells[5]);
    }

    [Fact]
    public async Task HandleExecuteAsync_BindAsksFormatPerColumn_ShouldSendEachColumnInItsOwn()
    {
        var (fields, cells) = await RunAsync([0, 1, 0, 1, 0, 0]);

        Assert.Equal([0, 1, 0, 1, 0, 0], fields.Select(static f => (int)f.Format));
        Assert.Equal("1", Encoding.UTF8.GetString(cells[0]!));
        Assert.Equal(150.5, BinaryPrimitives.ReadDoubleBigEndian(cells[1]));
        Assert.Equal("5000000000", Encoding.UTF8.GetString(cells[2]!));
        Assert.Equal([1], cells[3]);
    }

    [Fact]
    public async Task HandleExecuteAsync_BindAsksNoFormat_ShouldSendTextAsPostgreSqlWritesIt()
    {
        var (fields, cells) = await RunAsync([]);

        Assert.All(fields, static f => Assert.Equal(0, f.Format));
        Assert.Equal(["1", "150.5", "5000000000", "t", "x"], cells.Take(5).Select(static c => Encoding.UTF8.GetString(c!)));
        Assert.Null(cells[5]);
    }

    [Fact]
    public async Task HandleQueryAsync_ServerCultureWritesCommaDecimals_ShouldStillSendInvariantText()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var cells = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
            {
                await StartAsync(stream, cancellationToken);
                await CreateFixtureAsync(stream, cancellationToken);
                var messages = await QueryAsync(stream, Select, cancellationToken);
                return DataRowCells(messages.Single(static m => m.Type == (byte)'D'));
            });

            Assert.Equal("150.5", Encoding.UTF8.GetString(cells[1]!));
            Assert.Equal("t", Encoding.UTF8.GetString(cells[3]!));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task HandleDescribeAsync_StatementBeforeBind_ShouldReportTextFormat()
    {
        var types = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket("s1", Select), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', "s1"), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return RowDescriptionFields(messages.Single(static m => m.Type == (byte)'T'));
        });

        Assert.All(types, static f => Assert.Equal(0, f.Format));
    }

    private async Task<(List<(string Name, int TypeOid, short Format)> Fields, List<byte[]?> Cells)> RunAsync(short[] resultFormats)
        => await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket(string.Empty, Select), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty, resultFormats), cancellationToken);
            await stream.WriteAsync(DescribePacket('P', string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return (RowDescriptionFields(messages.Single(static m => m.Type == (byte)'T')),
                DataRowCells(messages.Single(static m => m.Type == (byte)'D')));
        });

    private static async Task CreateFixtureAsync(System.Net.Sockets.NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS formats (id INTEGER, total REAL, big BIGINT, flag BOOLEAN, note TEXT, missing TEXT)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM formats", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO formats VALUES (1, 150.5, 5000000000, true, 'x', NULL)", cancellationToken);
    }
}
