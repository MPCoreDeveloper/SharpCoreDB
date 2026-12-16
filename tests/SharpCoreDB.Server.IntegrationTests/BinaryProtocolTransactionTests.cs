// <copyright file="BinaryProtocolTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The PostgreSQL wire endpoint takes part in the database's transaction model (issue #564), as gRPC does: BEGIN,
/// COMMIT and ROLLBACK are session transactions, the first write takes ownership of the database's storage
/// transaction, every other statement enters the transaction gate, a failed statement leaves the transaction failed
/// until it ends, a simple query of several statements is one implicit transaction, ReadyForQuery reports the
/// transaction status (I, T or E), and a connection that closes mid-transaction rolls it back and releases the gate.
/// </summary>
public sealed class BinaryProtocolTransactionTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleQueryAsync_BeginInsertRollback_DiscardsTheWriteAndReportsTheStatus()
    {
        var (statuses, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            List<char> seen = [];
            foreach (var sql in new[] { "BEGIN", "INSERT INTO tx_rows VALUES (1)", "ROLLBACK" })
            {
                seen.Add(Status(await QueryAsync(stream, sql, cancellationToken)));
            }

            return (seen, await CountAsync(stream, cancellationToken));
        });

        Assert.Equal(['T', 'T', 'I'], statuses);
        Assert.Equal("0", count);
    }

    [Fact]
    public async Task HandleQueryAsync_BeginInsertCommit_IsVisibleToAnotherConnection()
    {
        await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "BEGIN", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
            Assert.Equal('I', Status(await QueryAsync(stream, "COMMIT", cancellationToken)));
            return true;
        });

        var count = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await CountAsync(stream, cancellationToken);
        });

        Assert.Equal("1", count);
    }

    [Fact]
    public async Task HandleQueryAsync_ErrorInTransaction_FailsItUntilRollback()
    {
        var (afterError, refused, afterRefused, afterRollback, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "BEGIN", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
            var error = await QueryAsync(stream, "SELECT * FROM tx_missing_table", cancellationToken);
            var next = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (2)", cancellationToken);
            var rollback = await QueryAsync(stream, "ROLLBACK", cancellationToken);
            return (Status(error), SqlState(next), Status(next), Status(rollback), await CountAsync(stream, cancellationToken));
        });

        Assert.Equal('E', afterError);
        Assert.Equal("25P02", refused);
        Assert.Equal('E', afterRefused);
        Assert.Equal('I', afterRollback);
        Assert.Equal("0", count);
    }

    [Fact]
    public async Task HandleQueryAsync_MultiStatementQueryWithError_RollsBackTheEarlierStatements()
    {
        var (status, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            var messages = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (1); SELECT * FROM tx_missing_table", cancellationToken);
            Assert.Contains(messages, static m => m.Type == (byte)'E');
            return (Status(messages), await CountAsync(stream, cancellationToken));
        });

        Assert.Equal('I', status);
        Assert.Equal("0", count);
    }

    [Fact]
    public async Task HandleConnectionAsync_ClosedMidTransaction_RollsBackAndReleasesTheDatabase()
    {
        await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "BEGIN", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
            return true; // the connection closes with the transaction open
        });

        await WaitForAsync(() => Gate().Owner is null, TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        var count = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (2)", cancellationToken);
            return await CountAsync(stream, cancellationToken);
        });

        Assert.Equal("1", count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the next connection waited {watch.Elapsed} for the gate");
    }

    [Fact]
    public async Task HandleQueryAsync_OpenTransaction_MakesAnotherConnectionWaitAndNotSeeItsWrites()
    {
        var (waited, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "BEGIN", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);

            // While this transaction holds the database's storage transaction, another connection's read waits for it
            // to end, as in PostgreSQL, rather than reading the uncommitted row.
            var read = ConverseAsync(_fixture, async (otherStream, otherToken) =>
            {
                await StartAsync(otherStream, otherToken);
                return await CountAsync(otherStream, otherToken);
            });

            var finishedEarly = await Task.WhenAny(read, Task.Delay(TimeSpan.FromMilliseconds(750), cancellationToken)) == read;
            _ = await QueryAsync(stream, "ROLLBACK", cancellationToken);
            return (!finishedEarly, await read);
        });

        Assert.True(waited, "the other connection's read did not wait for the open transaction");
        Assert.Equal("0", count);
    }

    [Fact]
    public async Task HandleConnectionAsync_ClosedWithReadOnlyTransaction_LeavesAnotherConnectionsTransaction()
    {
        var count = await ConverseAsync(_fixture, async (writer, cancellationToken) =>
        {
            await StartAsync(writer, cancellationToken);
            await CreateTableAsync(writer, cancellationToken);

            // A connection that begins a transaction and only reads owns no storage transaction; closing it rolls back
            // nothing, least of all the transaction another connection then holds.
            await ConverseAsync(_fixture, async (reader, readerToken) =>
            {
                await StartAsync(reader, readerToken);
                _ = await QueryAsync(reader, "BEGIN", readerToken);
                _ = await CountAsync(reader, readerToken);
                _ = await QueryAsync(writer, "BEGIN", cancellationToken);
                _ = await QueryAsync(writer, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
                return true;
            });

            await WaitForAsync(() => true, cancellationToken);
            _ = await QueryAsync(writer, "COMMIT", cancellationToken);
            return await CountAsync(writer, cancellationToken);
        });

        Assert.Equal("1", count);
    }

    [Fact]
    public async Task HandleSyncAsync_BatchWithError_RollsBackItsEarlierExecutesAndSkipsTheRest()
    {
        // What Npgsql sends for a command of several statements, or an NpgsqlBatch: Parse, Bind and Execute for each,
        // then one Sync. As in PostgreSQL they run in one implicit transaction, and an error discards the rest.
        var (batch, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            await SendExecuteAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
            await SendExecuteAsync(stream, "SELECT * FROM tx_missing_table", cancellationToken);
            await SendExecuteAsync(stream, "INSERT INTO tx_rows VALUES (2)", cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return (await ReadUntilReadyAsync(stream, cancellationToken), await CountAsync(stream, cancellationToken));
        });

        Assert.Single(batch, static m => m.Type == (byte)'E');
        Assert.Single(batch, static m => m.Type == (byte)'C'); // the first INSERT's; nothing after the error ran
        Assert.Equal('I', Status(batch));
        Assert.Equal("0", count);
    }

    [Fact]
    public async Task HandleExecuteAsync_BeginThenCommitAcrossSyncs_ReportsTheStatusAndCommits()
    {
        // What Npgsql's BeginTransaction(), an INSERT and Commit() send: each batch ends in Sync, the transaction open
        // across them.
        var (statuses, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            List<char> seen = [];
            foreach (var batch in new[] { new[] { "BEGIN", "INSERT INTO tx_rows VALUES (1)" }, ["COMMIT"] })
            {
                foreach (var sql in batch)
                {
                    await SendExecuteAsync(stream, sql, cancellationToken);
                }

                await stream.WriteAsync(SyncPacket(), cancellationToken);
                seen.Add(Status(await ReadUntilReadyAsync(stream, cancellationToken)));
            }

            return (seen, await CountAsync(stream, cancellationToken));
        });

        Assert.Equal(['T', 'I'], statuses);
        Assert.Equal("1", count);
    }

    [Fact]
    public async Task HandleExecuteAsync_ErrorInExplicitTransaction_FailsItAcrossSyncs()
    {
        var (afterError, refused, afterRollback, count) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateTableAsync(stream, cancellationToken);
            await SendExecuteAsync(stream, "BEGIN", cancellationToken);
            await SendExecuteAsync(stream, "INSERT INTO tx_rows VALUES (1)", cancellationToken);
            await SendExecuteAsync(stream, "SELECT * FROM tx_missing_table", cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var first = await ReadUntilReadyAsync(stream, cancellationToken);

            await SendExecuteAsync(stream, "INSERT INTO tx_rows VALUES (2)", cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var second = await ReadUntilReadyAsync(stream, cancellationToken);

            await SendExecuteAsync(stream, "ROLLBACK", cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var third = await ReadUntilReadyAsync(stream, cancellationToken);
            return (Status(first), SqlState(second), Status(third), await CountAsync(stream, cancellationToken));
        });

        Assert.Equal('E', afterError);
        Assert.Equal("25P02", refused);
        Assert.Equal('I', afterRollback);
        Assert.Equal("0", count);
    }

    [Theory]
    [InlineData("SAVEPOINT s1")]
    [InlineData("ROLLBACK TO SAVEPOINT s1")]
    [InlineData("RELEASE SAVEPOINT s1")]
    public async Task HandleQueryAsync_Savepoint_IsRefusedAsUnsupported(string sql)
    {
        var state = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "BEGIN", cancellationToken);
            var messages = await QueryAsync(stream, sql, cancellationToken);
            _ = await QueryAsync(stream, "ROLLBACK", cancellationToken);
            return SqlState(messages);
        });

        Assert.Equal("0A000", state);
    }

    /// <summary>Sends Parse, Bind and Execute of one statement on the unnamed statement and portal, without Sync.</summary>
    private static async Task SendExecuteAsync(NetworkStream stream, string sql, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(ParsePacket(string.Empty, sql), cancellationToken);
        await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
        await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
    }

    private DatabaseTransactionGate Gate() => _fixture.DatabaseRegistry!.GetDatabase("testdb")!.TransactionGate;

    /// <summary>
    /// Waits up to 5 seconds for <paramref name="condition"/>, then 250 ms more: the server cleans up a closed connection
    /// after the client has gone.
    /// </summary>
    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50, cancellationToken);
        }

        await Task.Delay(250, cancellationToken);
    }

    private static async Task CreateTableAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS tx_rows (id INTEGER)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM tx_rows", cancellationToken);
    }

    private static async Task<string> CountAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var messages = await QueryAsync(stream, "SELECT COUNT(*) FROM tx_rows", cancellationToken);
        return Encoding.UTF8.GetString(DataRowCells(messages.Single(static m => m.Type == (byte)'D'))[0]!);
    }

    /// <summary>The transaction status a ReadyForQuery reports: I idle, T in a transaction, E in a failed one.</summary>
    private static char Status(List<BackendMessage> messages) => (char)messages[^1].Payload[0];

    private static string? SqlState(List<BackendMessage> messages)
    {
        var error = messages.FirstOrDefault(static m => m.Type == (byte)'E');
        if (error.Payload is null)
        {
            return null;
        }

        return Encoding.UTF8.GetString(error.Payload).Split('\0').FirstOrDefault(static f => f.StartsWith('C'))?[1..];
    }
}
