// <copyright file="BinaryProtocolDescribeOnceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Net.Sockets;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A portal's SELECT runs once. Describe learns a SELECT's columns by running it, and Execute ran it again, doubling
/// its cost for every command Npgsql sends (Parse, Bind, Describe, Execute). Describe now keeps the rows it read for
/// the portal's Execute, so a row another session writes in between is not among them, as if the query had run a
/// moment earlier. A new Bind, whose parameters may differ, or any other statement of the same session, which may
/// change what the SELECT reads, lets them go, so the session always sees its own writes.
/// </summary>
public sealed class BinaryProtocolDescribeOnceTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleExecuteAsync_PortalDescribedFirst_ShouldRunTheSelectOnce()
    {
        var ids = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await DescribePortalAsync(stream, "SELECT id FROM describe_once ORDER BY id", [], cancellationToken);

            // Another session writes after Describe ran the SELECT: a second run at Execute would return this row.
            await _fixture.ExecuteSetupSqlAsync("INSERT INTO describe_once VALUES (3)");

            return await ExecutePortalAsync(stream, cancellationToken);
        });

        Assert.Equal(["1", "2"], ids);
    }

    [Fact]
    public async Task HandleExecuteAsync_SameSessionWritesAfterDescribe_ShouldSeeItsOwnWrite()
    {
        var ids = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await DescribePortalAsync(stream, "SELECT id FROM describe_once ORDER BY id", [], cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO describe_once VALUES (3)", cancellationToken);
            return await ExecutePortalAsync(stream, cancellationToken);
        });

        Assert.Equal(["1", "2", "3"], ids);
    }

    [Fact]
    public async Task HandleExecuteAsync_PortalBoundAgainAfterDescribe_ShouldRunWithTheNewParameters()
    {
        var ids = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await DescribePortalAsync(stream, "SELECT id FROM describe_once WHERE id = $1", ["1"], cancellationToken);
            await stream.WriteAsync(BindPacket("p1", "s1", "2"), cancellationToken);
            return await ExecutePortalAsync(stream, cancellationToken);
        });

        Assert.Equal(["2"], ids);
    }

    [Fact]
    public async Task HandleExecuteAsync_PortalExecutedTwice_ShouldRunTheSelectEachTime()
    {
        var ids = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await DescribePortalAsync(stream, "SELECT id FROM describe_once ORDER BY id", [], cancellationToken);
            _ = await ExecutePortalAsync(stream, cancellationToken);
            await _fixture.ExecuteSetupSqlAsync("INSERT INTO describe_once VALUES (3)");
            return await ExecutePortalAsync(stream, cancellationToken);
        });

        Assert.Equal(["1", "2", "3"], ids);
    }

    /// <summary>Parses statement <c>s1</c>, binds portal <c>p1</c> and describes it, reading up to its RowDescription.</summary>
    private static async Task DescribePortalAsync(NetworkStream stream, string sql, string?[] parameters, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(ParsePacket("s1", sql), cancellationToken);
        await stream.WriteAsync(BindPacket("p1", "s1", parameters), cancellationToken);
        await stream.WriteAsync(DescribePacket('P', "p1"), cancellationToken);
        await stream.WriteAsync(SyncPacket(), cancellationToken);
        var messages = await ReadUntilReadyAsync(stream, cancellationToken);
        Assert.Contains(messages, static m => m.Type == (byte)'T');
    }

    private static async Task<List<string>> ExecutePortalAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(ExecutePacket("p1"), cancellationToken);
        await stream.WriteAsync(SyncPacket(), cancellationToken);
        var messages = await ReadUntilReadyAsync(stream, cancellationToken);
        return [.. messages.Where(static m => m.Type == (byte)'D').Select(static m => Encoding.UTF8.GetString(DataRowCells(m)[0]!))];
    }

    private static async Task CreateFixtureAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_once (id INTEGER)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM describe_once", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO describe_once VALUES (1)", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO describe_once VALUES (2)", cancellationToken);
    }
}
