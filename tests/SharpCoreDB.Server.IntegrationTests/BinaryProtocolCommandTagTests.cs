// <copyright file="BinaryProtocolCommandTagTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// An INSERT, UPDATE or DELETE ends in a CommandComplete whose tag counts the rows it changed (<c>INSERT 0 2</c>,
/// <c>UPDATE 1</c>), as clients report it: ADO.NET's <c>ExecuteNonQuery</c> through Npgsql returns this number.
/// The tag said 0 whatever the statement changed.
/// </summary>
public sealed class BinaryProtocolCommandTagTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleQueryAsync_DataChanges_ShouldCountTheRowsEachChanged()
    {
        var tags = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS tags_simple (id INTEGER, note TEXT)", cancellationToken);
            _ = await QueryAsync(stream, "DELETE FROM tags_simple", cancellationToken);

            List<string> seen = [];
            foreach (var sql in new[]
            {
                "INSERT INTO tags_simple VALUES (1, 'a')",
                "INSERT INTO tags_simple VALUES (2, 'b')",
                "INSERT INTO tags_simple VALUES (3, 'b')",
                "UPDATE tags_simple SET note = 'c' WHERE note = 'b'",
                "UPDATE tags_simple SET note = 'd' WHERE id = 99",
                "DELETE FROM tags_simple WHERE id = 1",
            })
            {
                seen.Add(Tag(await QueryAsync(stream, sql, cancellationToken)));
            }

            return seen;
        });

        Assert.Equal(["INSERT 0 1", "INSERT 0 1", "INSERT 0 1", "UPDATE 2", "UPDATE 0", "DELETE 1"], tags);
    }

    [Fact]
    public async Task HandleExecuteAsync_DataChange_ShouldCountTheRowsItChanged()
    {
        var tag = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS tags_extended (id INTEGER)", cancellationToken);
            _ = await QueryAsync(stream, "DELETE FROM tags_extended", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tags_extended VALUES (1)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tags_extended VALUES (2)", cancellationToken);

            await stream.WriteAsync(ParsePacket(string.Empty, "UPDATE tags_extended SET id = id + 10"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return Tag(await ReadUntilReadyAsync(stream, cancellationToken));
        });

        Assert.Equal("UPDATE 2", tag);
    }

    [Fact]
    public async Task HandleQueryAsync_DdlWithWhitespaceBetweenKeywords_ShouldReportTheDdlTag()
    {
        // Issue #1166: the command tag matched only a literal single-space prefix, so whitespace DDL answered "OK".
        var tags = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);

            List<string> seen = [];
            foreach (var sql in new[]
            {
                "CREATE  TABLE tags_ws_double (id INTEGER)",
                "CREATE\nTABLE tags_ws_newline (id INTEGER)",
                "CREATE\tTABLE tags_ws_tab (id INTEGER)",
                "DROP  TABLE tags_ws_tab",
            })
            {
                seen.Add(Tag(await QueryAsync(stream, sql, cancellationToken)));
            }

            return seen;
        });

        Assert.Equal(["CREATE TABLE", "CREATE TABLE", "CREATE TABLE", "DROP TABLE"], tags);
    }

    private static string Tag(List<BackendMessage> messages)
        => Encoding.UTF8.GetString(messages.Single(static m => m.Type == (byte)'C').Payload).TrimEnd('\0');
}
