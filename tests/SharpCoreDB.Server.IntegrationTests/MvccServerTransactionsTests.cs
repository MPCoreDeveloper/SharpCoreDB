// <copyright file="MvccServerTransactionsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The server on a multi-writer database (requirement R-CW, phase 3): the acceptance shapes R1–R4 of
/// <see cref="ConcurrentWriterRequirementTests"/> hold when the database is hosted with
/// <see cref="SharpCoreDB.ConcurrencyMode.MultiWriter"/> — a session's transaction is its own handle on the MVCC
/// store, so two open write transactions no longer wait for each other, a reader is never blocked, a commit never
/// waits, and a contested row is refused by name instead of blocking the database.
/// </summary>
public sealed class MvccServerTransactionsTests : IAsyncLifetime
{
    /// <summary>How long a statement may take when the requirement says it "does not wait for the other session".</summary>
    private static readonly TimeSpan ProgressWindow = TimeSpan.FromSeconds(2);

    private readonly TestServerFixture _fixture = new() { ConcurrencyMode = SharpCoreDB.ConcurrencyMode.MultiWriter };
    private CoreDatabaseService _service = null!;
    private string _sessionOne = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionOne = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS cw_mvcc (id INTEGER PRIMARY KEY, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync("DELETE FROM cw_mvcc");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO cw_mvcc VALUES (1, 'seed')");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO cw_mvcc VALUES (2, 'seed')");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    /// <summary>R1: two open write transactions on different rows both make progress — the conflict is a row, not the database.</summary>
    [Fact]
    public async Task R1_TwoSessionsWithOpenUpdateTransactions_BothMakeProgress()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_mvcc SET v = 'one' WHERE id = 1", token), ProgressWindow),
                "R1 setup: the first UPDATE did not complete.");
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(sessionTwo, "UPDATE cw_mvcc SET v = 'two' WHERE id = 2", token), ProgressWindow),
                "R1 not met: session two's UPDATE on another row waited for session one's open transaction.");

            await CommitAsync(_sessionOne, first.TransactionId);
            await CommitAsync(sessionTwo, second.TransactionId);

            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_mvcc WHERE id = 1 AND v = 'one'"));
            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_mvcc WHERE id = 2 AND v = 'two'"));
        }
        finally
        {
            await RollbackQuietlyAsync(sessionTwo, second.TransactionId);
            await RollbackQuietlyAsync(_sessionOne, first.TransactionId);
        }
    }

    /// <summary>R2: a reader is not blocked by another session's open write transaction, and does not see its write.</summary>
    [Fact]
    public async Task R2_AReaderIsNotBlockedByAnotherSessionsOpenWriteTransaction()
    {
        var reader = await _fixture.CreateSessionAsync();
        var writer = await BeginAsync(_sessionOne);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_mvcc SET v = 'writer' WHERE id = 1", token), ProgressWindow),
                "R2 setup: the writer's UPDATE did not complete.");
            Assert.True(
                await RunsWithinAsync(token => QueryAsync(reader, "SELECT id FROM cw_mvcc WHERE id = 1", token), ProgressWindow),
                "R2 not met: a reader waited for another session's open write transaction.");

            // The reader sees the committed row, never the open writer's version of it.
            Assert.Equal(1, await QueryRowCountAsync(reader, "SELECT id FROM cw_mvcc WHERE id = 1 AND v = 'seed'"));
        }
        finally
        {
            await RollbackQuietlyAsync(_sessionOne, writer.TransactionId);
        }
    }

    /// <summary>R3: a second session commits while another transaction is open — the commit does not wait for it.</summary>
    [Fact]
    public async Task R3_CommittingASecondSession_DoesNotWaitForAnotherOpenTransaction()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_mvcc SET v = 'owner' WHERE id = 1", token), ProgressWindow),
                "R3 setup: session one's UPDATE did not complete.");
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(sessionTwo, "INSERT INTO cw_mvcc VALUES (20, 'two')", token), ProgressWindow),
                "R3 setup: session two's INSERT did not complete.");

            var committed = await RunsWithinAsync(token => CommitAsync(sessionTwo, second.TransactionId, token), ProgressWindow);
            Assert.True(committed, "R3 not met: session two's COMMIT waited for session one's open transaction.");
            Assert.Equal(1, await QueryRowCountAsync(sessionTwo, "SELECT id FROM cw_mvcc WHERE id = 20"));
        }
        finally
        {
            await RollbackQuietlyAsync(sessionTwo, second.TransactionId);
            await RollbackQuietlyAsync(_sessionOne, first.TransactionId);
        }
    }

    /// <summary>R4: the contested row is refused by name — the database and the session's other rows are not.</summary>
    [Fact]
    public async Task R4_TheContestedRowIsRefusedByName_AndTheOtherRowsStillCommit()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            await NonQueryAsync(_sessionOne, "UPDATE cw_mvcc SET v = 'owner' WHERE id = 1");
            await NonQueryAsync(sessionTwo, "UPDATE cw_mvcc SET v = 'other' WHERE id = 2");

            var conflict = await Assert.ThrowsAsync<RpcException>(
                () => NonQueryAsync(sessionTwo, "UPDATE cw_mvcc SET v = 'challenger' WHERE id = 1"));
            Assert.Equal(StatusCode.Aborted, conflict.StatusCode); // retryable, as SQLSTATE 40001 is on the wire
            Assert.Contains("cw_mvcc.1", conflict.Status.Detail, StringComparison.Ordinal);

            // The refused row did not take session two's other work with it: both transactions still commit.
            await CommitAsync(_sessionOne, first.TransactionId);
            await CommitAsync(sessionTwo, second.TransactionId);

            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_mvcc WHERE id = 1 AND v = 'owner'"));
            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_mvcc WHERE id = 2 AND v = 'other'"));
        }
        finally
        {
            await RollbackQuietlyAsync(sessionTwo, second.TransactionId);
            await RollbackQuietlyAsync(_sessionOne, first.TransactionId);
        }
    }

    private Task<BeginTxResponse> BeginAsync(string sessionId) =>
        _service.BeginTransaction(
            new BeginTxRequest { SessionId = sessionId, IsolationLevel = IsolationLevel.ReadCommitted },
            TestServerCallContext.Create());

    private Task<CommitTxResponse> CommitAsync(string sessionId, string transactionId, CancellationToken token = default) =>
        _service.CommitTransaction(
            new CommitTxRequest { SessionId = sessionId, TransactionId = transactionId },
            TestServerCallContext.Create(token));

    private async Task RollbackQuietlyAsync(string sessionId, string transactionId)
    {
        try
        {
            await _service.RollbackTransaction(
                new RollbackTxRequest { SessionId = sessionId, TransactionId = transactionId },
                TestServerCallContext.Create());
        }
        catch (Exception)
        {
            // The transaction may already be gone: committed, or failed by a cancelled statement.
        }
    }

    private Task<NonQueryResponse> NonQueryAsync(string sessionId, string sql, CancellationToken token = default) =>
        _service.ExecuteNonQuery(
            new NonQueryRequest { SessionId = sessionId, Sql = sql },
            TestServerCallContext.Create(token));

    private async Task QueryAsync(string sessionId, string sql, CancellationToken token)
    {
        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = sessionId, Sql = sql },
            writer,
            TestServerCallContext.Create(token));
    }

    private async Task<int> QueryRowCountAsync(string sessionId, string sql)
    {
        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = sessionId, Sql = sql },
            writer,
            TestServerCallContext.Create());

        return writer.Responses.Sum(response => response.Rows.Count);
    }

    /// <summary>
    /// Runs <paramref name="action"/> and reports whether it finished within <paramref name="window"/>; an RPC error
    /// counts as "did not make progress" and a timed-out call is cancelled.
    /// </summary>
    private static async Task<bool> RunsWithinAsync(Func<CancellationToken, Task> action, TimeSpan window)
    {
        using var cancellation = new CancellationTokenSource();
        var task = action(cancellation.Token);
        if (await Task.WhenAny(task, Task.Delay(window)) == task)
        {
            try
            {
                await task;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        await cancellation.CancelAsync();
        try
        {
            await task;
        }
        catch (Exception)
        {
            // The timeout is the requirement failure the caller reports.
        }

        return false;
    }
}
