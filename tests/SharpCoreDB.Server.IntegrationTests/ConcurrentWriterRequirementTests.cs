// <copyright file="ConcurrentWriterRequirementTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Requirement R-CW (<c>docs/storage/CONCURRENT_WRITERS_REQUIREMENT.md</c>): two sessions with open write transactions on
/// one database make progress without waiting for each other, and a reader is not blocked by an open writer.
/// <para>
/// These are the acceptance tests of the requirement: R1, R2 and R3 failed on the single-writer engine, where a
/// transaction whose write had been materialised owned the database's single storage transaction
/// (<c>DatabaseTransactionGate</c>) until it committed, so another session's write, read and commit all waited for it.
/// They now run against a database hosted with <c>ConcurrencyMode.MultiWriter</c> — the MVCC store, where a session's
/// transaction is its own <c>IMvccTransaction</c> — and pass unchanged. R0 pins what already worked on either engine:
/// two buffered single-row INSERTs (issue #613).
/// </para>
/// <para>
/// Run by hand: <c>SharpCoreDB.Server.IntegrationTests.exe -filterVSTest
/// "FullyQualifiedName~ConcurrentWriterRequirementTests"</c>. The trait is off: the default CI run enforces them.
/// </para>
/// </summary>
public sealed class ConcurrentWriterRequirementTests : IAsyncLifetime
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

        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS cw_req (id INTEGER PRIMARY KEY, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync("DELETE FROM cw_req");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO cw_req VALUES (1, 'seed')");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO cw_req VALUES (2, 'seed')");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    /// <summary>
    /// R0 (already met, green): a single-row INSERT is buffered per session (issue #613), so two sessions can hold an
    /// INSERT each without one waiting for the other. The commits then serialize on the gate, which the requirement
    /// allows.
    /// </summary>
    [Fact]
    public async Task R0_TwoSessionsWithBufferedInserts_BothWritesCompleteWhileBothTransactionsAreOpen()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);

        var firstProgressed = await RunsWithinAsync(
            token => NonQueryAsync(_sessionOne, "INSERT INTO cw_req VALUES (10, 'a')", token), ProgressWindow);
        var secondProgressed = await RunsWithinAsync(
            token => NonQueryAsync(sessionTwo, "INSERT INTO cw_req VALUES (11, 'b')", token), ProgressWindow);

        Assert.True(firstProgressed, "R0: session one's buffered INSERT did not complete.");
        Assert.True(secondProgressed, "R0: session two's buffered INSERT waited for session one's open transaction.");

        await CommitAsync(_sessionOne, first.TransactionId);
        await CommitAsync(sessionTwo, second.TransactionId);

        Assert.Equal(2, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_req WHERE id IN (10, 11)"));
    }

    /// <summary>
    /// R1: two open write transactions on <b>different rows</b> both make progress. An UPDATE cannot be buffered, so on
    /// the single-writer engine session one's transaction owned the gate and session two's UPDATE on row 2 had to wait
    /// for it; on the multi-writer database the conflict is a row, not the database.
    /// </summary>
    [Fact]
    public async Task R1_TwoSessionsWithOpenUpdateTransactions_BothMakeProgress()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_req SET v = 'one' WHERE id = 1", token), ProgressWindow),
                "R1 setup: the first UPDATE did not complete.");

            var secondProgressed = await RunsWithinAsync(
                token => NonQueryAsync(sessionTwo, "UPDATE cw_req SET v = 'two' WHERE id = 2", token), ProgressWindow);

            Assert.True(
                secondProgressed,
                "R1 not met: session two's UPDATE on another row waited for session one's open transaction — one storage " +
                "transaction and one gate per database serialize writers for the whole transaction.");
        }
        finally
        {
            await RollbackQuietlyAsync(sessionTwo, second.TransactionId);
            await RollbackQuietlyAsync(_sessionOne, first.TransactionId);
        }
    }

    /// <summary>
    /// R2: a reader is not blocked by another session's open write transaction. On the single-writer engine every
    /// other statement — reads included — entered the gate, so a SELECT waited for the whole writer transaction; on
    /// the multi-writer database it reads a pinned snapshot of the committed state.
    /// </summary>
    [Fact]
    public async Task R2_AReaderIsNotBlockedByAnotherSessionsOpenWriteTransaction()
    {
        var reader = await _fixture.CreateSessionAsync();
        var writer = await BeginAsync(_sessionOne);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_req SET v = 'writer' WHERE id = 1", token), ProgressWindow),
                "R2 setup: the writer's UPDATE did not complete.");

            var readProgressed = await RunsWithinAsync(
                token => QueryAsync(reader, "SELECT id FROM cw_req WHERE id = 2", token), ProgressWindow);

            Assert.True(
                readProgressed,
                "R2 not met: a reader waited for another session's open write transaction — reads enter the database gate too.");
        }
        finally
        {
            await RollbackQuietlyAsync(_sessionOne, writer.TransactionId);
        }
    }

    /// <summary>
    /// R3: a second session can commit while another transaction is open. On the single-writer engine session two's
    /// buffered INSERT only reached the database at commit (materialisation), which took the gate and waited for
    /// session one; on the multi-writer database the commit is the session's own.
    /// </summary>
    [Fact]
    public async Task R3_CommittingASecondSession_DoesNotWaitForAnotherOpenTransaction()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(_sessionOne, "UPDATE cw_req SET v = 'owner' WHERE id = 1", token), ProgressWindow),
                "R3 setup: session one's UPDATE did not complete.");
            Assert.True(
                await RunsWithinAsync(token => NonQueryAsync(sessionTwo, "INSERT INTO cw_req VALUES (20, 'two')", token), ProgressWindow),
                "R3 setup: session two's buffered INSERT did not complete.");

            var committed = await RunsWithinAsync(token => CommitAsync(sessionTwo, second.TransactionId, token), ProgressWindow);

            Assert.True(
                committed,
                "R3 not met: session two's COMMIT waited for session one's open transaction — the buffered INSERT " +
                "materialises under the gate at commit.");
        }
        finally
        {
            await RollbackQuietlyAsync(sessionTwo, second.TransactionId);
            await RollbackQuietlyAsync(_sessionOne, first.TransactionId);
        }
    }

    /// <summary>
    /// R4: a conflict is confined to what the transactions touch. Two writers of the same row do not wait for each
    /// other — the second is refused with the retryable status (SQLSTATE 40001 on the wire), and the session keeps
    /// every other row it wrote.
    /// </summary>
    [Fact]
    public async Task R4_TheContestedRowIsRefused_NotTheDatabase()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);
        try
        {
            await NonQueryAsync(_sessionOne, "UPDATE cw_req SET v = 'owner' WHERE id = 1");
            await NonQueryAsync(sessionTwo, "UPDATE cw_req SET v = 'other' WHERE id = 2");

            var conflict = await Assert.ThrowsAsync<RpcException>(
                () => NonQueryAsync(sessionTwo, "UPDATE cw_req SET v = 'challenger' WHERE id = 1"));
            Assert.Equal(StatusCode.Aborted, conflict.StatusCode);
            Assert.Contains("cw_req.1", conflict.Status.Detail, StringComparison.Ordinal);

            await CommitAsync(_sessionOne, first.TransactionId);
            await CommitAsync(sessionTwo, second.TransactionId);

            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_req WHERE id = 1 AND v = 'owner'"));
            Assert.Equal(1, await QueryRowCountAsync(_sessionOne, "SELECT id FROM cw_req WHERE id = 2 AND v = 'other'"));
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
    /// Runs <paramref name="action"/> and reports whether it finished within <paramref name="window"/>; a refusal
    /// (the gate answered busy) counts as "did not make progress" and a timed-out call is cancelled.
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

