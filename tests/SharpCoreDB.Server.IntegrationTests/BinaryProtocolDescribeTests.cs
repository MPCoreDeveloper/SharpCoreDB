// <copyright file="BinaryProtocolDescribeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The extended query protocol's Describe answers what it is asked about. A statement ('S') is described by
/// ParameterDescription and then RowDescription or NoData; a portal ('P') by RowDescription or NoData alone, the way
/// Npgsql asks for every command. A catalog query's columns are described at Describe, and its Execute sends rows only.
/// </summary>
public sealed class BinaryProtocolDescribeTests : IAsyncLifetime
{
    private const string CatalogQuery = "SELECT * FROM information_schema.columns WHERE table_name = 'describe_catalog'";

    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleDescribeAsync_Portal_ShouldSendRowDescriptionWithoutParameterDescription()
    {
        var types = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_portal (id INTEGER, note TEXT)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO describe_portal VALUES (1, 'one')", cancellationToken);

            await stream.WriteAsync(ParsePacket(string.Empty, "SELECT id, note FROM describe_portal"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(DescribePacket('P', string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return Types(await ReadUntilReadyAsync(stream, cancellationToken));
        });

        Assert.Equal("12TDCZ", types);
    }

    [Fact]
    public async Task HandleDescribeAsync_Statement_ShouldSendParameterDescriptionFirst()
    {
        var types = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_statement (id INTEGER)", cancellationToken);

            await stream.WriteAsync(ParsePacket("s1", "SELECT id FROM describe_statement"), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', "s1"), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return Types(await ReadUntilReadyAsync(stream, cancellationToken));
        });

        Assert.Equal('1', types[0]);
        Assert.Equal('t', types[1]);
        Assert.Contains(types[2], "Tn");
        Assert.Equal('Z', types[^1]);
    }

    [Fact]
    public async Task HandleDescribeAsync_CatalogQueryPortal_ShouldDescribeColumnsOnceBeforeRows()
    {
        var (types, names) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_catalog (id INTEGER, note TEXT)", cancellationToken);

            await stream.WriteAsync(ParsePacket(string.Empty, CatalogQuery), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(DescribePacket('P', string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return (Types(messages), RowDescriptionNames(messages.Single(static m => m.Type == (byte)'T')));
        });

        Assert.Equal("12TDDCZ", types);
        Assert.Contains("column_name", names);
    }

    [Fact]
    public async Task HandleExecuteAsync_CatalogQueryWithoutDescribe_ShouldSendRowsOnly()
    {
        var types = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_catalog (id INTEGER, note TEXT)", cancellationToken);

            await stream.WriteAsync(ParsePacket(string.Empty, CatalogQuery), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return Types(await ReadUntilReadyAsync(stream, cancellationToken));
        });

        Assert.Equal("12DDCZ", types);
    }

    private static string Types(List<BackendMessage> messages)
        => Encoding.ASCII.GetString([.. messages.Where(static m => m.Type is not ((byte)'N' or (byte)'S')).Select(static m => m.Type)]);
}
