// <copyright file="BinaryProtocolEmptyResultTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A SELECT that matches no rows is still a result: it is described by its columns (RowDescription), as PostgreSQL
/// describes it, not by NoData, which tells a client the statement returns no rows at all. The columns are resolved
/// from the statement's projection and the live schema (<see cref="SharpCoreDB.Server.Core.QueryResultColumns"/>),
/// as the gRPC and REST surfaces already do, and typed as a result with rows would type them.
/// </summary>
public sealed class BinaryProtocolEmptyResultTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleQueryAsync_SelectMatchingNoRows_ShouldDescribeItsColumns()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            return await QueryAsync(stream, "SELECT id, note FROM empty_result WHERE id = 99", cancellationToken);
        });

        Assert.Equal("TCZ", Types(messages));
        var fields = RowDescriptionFields(messages[0]);
        Assert.Equal(["id", "note"], fields.Select(static f => f.Name));
        Assert.Equal([23, 25], fields.Select(static f => f.TypeOid));
        Assert.Equal("SELECT 0", Encoding.UTF8.GetString(messages[1].Payload).TrimEnd('\0'));
    }

    [Fact]
    public async Task HandleQueryAsync_SelectStarMatchingNoRows_ShouldDescribeEveryColumn()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            return await QueryAsync(stream, "SELECT * FROM empty_result WHERE id = 99", cancellationToken);
        });

        Assert.Equal("TCZ", Types(messages));
        Assert.Equal(["id", "note", "total"], RowDescriptionFields(messages[0]).Select(static f => f.Name));
    }

    [Fact]
    public async Task HandleDescribeAsync_PortalMatchingNoRows_ShouldDescribeItsColumnsNotNoData()
    {
        var (types, fields) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket(string.Empty, "SELECT id, total FROM empty_result WHERE id = 99"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty, [1]), cancellationToken);
            await stream.WriteAsync(DescribePacket('P', string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return (Types(messages), RowDescriptionFields(messages.Single(static m => m.Type == (byte)'T')));
        });

        Assert.Equal("12TCZ", types);
        Assert.Equal(["id", "total"], fields.Select(static f => f.Name));
        Assert.Equal([23, 701], fields.Select(static f => f.TypeOid));
        Assert.All(fields, static f => Assert.Equal(1, f.Format));
    }

    private static async Task CreateFixtureAsync(System.Net.Sockets.NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS empty_result (id INTEGER, note TEXT, total REAL)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM empty_result", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO empty_result VALUES (1, 'one', 1.5)", cancellationToken);
    }

    private static string Types(List<BackendMessage> messages)
        => Encoding.ASCII.GetString([.. messages.Where(static m => m.Type is not ((byte)'N' or (byte)'S')).Select(static m => m.Type)]);
}
