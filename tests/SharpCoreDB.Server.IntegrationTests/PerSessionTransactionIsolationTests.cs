// <copyright file="PerSessionTransactionIsolationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #564 — the first slice of per-session transaction isolation.
/// <para>
/// A transaction is logical when it begins, so two sessions can begin at the same time. The first write takes
/// ownership of the database's single storage transaction; that session reads its own uncommitted writes, commit
/// makes them visible to everyone, and rollback discards them. Execution is serialized by a per-database gate
/// (see <c>docs/server/PER_SESSION_TRANSACTION_ISOLATION.md</c>).
/// </para>
/// </summary>
public sealed class PerSessionTransactionIsolationTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionOne = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionOne = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS tx_iso (id INTEGER, v TEXT)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task TwoSessions_CanBeginConcurrently()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();

        var first = await BeginAsync(_sessionOne);
        var second = await BeginAsync(sessionTwo);

        Assert.False(string.IsNullOrWhiteSpace(first.TransactionId));
        Assert.False(string.IsNullOrWhiteSpace(second.TransactionId));
        Assert.NotEqual(first.TransactionId, second.TransactionId);

        await RollbackAsync(_sessionOne, first.TransactionId);
        await RollbackAsync(sessionTwo, second.TransactionId);
    }

    [Fact]
    public async Task TransactionReadsItsOwnWrites_AndRollbackDiscardsThem()
    {
        var begin = await BeginAsync(_sessionOne);

        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7101, 'a')");

        // The writer reads its own uncommitted write.
        var insideTransaction = await QueryRowCountAsync(_sessionOne, "SELECT * FROM tx_iso WHERE id = 7101");
        Assert.Equal(1, insideTransaction);

        await RollbackAsync(_sessionOne, begin.TransactionId);

        // After rollback the row is gone for the same session outside a transaction.
        var afterRollback = await QueryRowCountAsync(_sessionOne, "SELECT * FROM tx_iso WHERE id = 7101");
        Assert.Equal(0, afterRollback);
    }

    [Fact]
    public async Task CommitMakesWritesVisibleToAnotherSession()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var begin = await BeginAsync(_sessionOne);

        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7102, 'b')");
        await CommitAsync(_sessionOne, begin.TransactionId);

        var otherSessionView = await QueryRowCountAsync(sessionTwo, "SELECT * FROM tx_iso WHERE id = 7102");
        Assert.Equal(1, otherSessionView);
    }

    [Fact]
    public async Task SequentialTransactions_SerializeWithoutCorruption()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();

        // First transaction: session one writes and commits.
        var firstBegin = await BeginAsync(_sessionOne);
        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7103, 'c')");
        await CommitAsync(_sessionOne, firstBegin.TransactionId);

        // Second transaction: session two writes and commits after the first released the database.
        var secondBegin = await BeginAsync(sessionTwo);
        await InsertAsync(sessionTwo, "INSERT INTO tx_iso VALUES (7104, 'd')");
        await CommitAsync(sessionTwo, secondBegin.TransactionId);

        var bothRows = await QueryRowCountAsync(_sessionOne, "SELECT * FROM tx_iso WHERE id IN (7103, 7104)");
        Assert.Equal(2, bothRows);
    }

    [Fact]
    public async Task RolledBackWrite_IsNeverVisibleToAnotherSession()
    {
        var sessionTwo = await _fixture.CreateSessionAsync();
        var begin = await BeginAsync(_sessionOne);

        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7105, 'e')");
        await RollbackAsync(_sessionOne, begin.TransactionId);

        // Another session (non-transactional) must never observe the rolled-back write.
        var otherSessionView = await QueryRowCountAsync(sessionTwo, "SELECT * FROM tx_iso WHERE id = 7105");
        Assert.Equal(0, otherSessionView);
    }

    [Fact]
    public async Task TransactionReadsItsOwnWrites_WithExplicitProjection()
    {
        var begin = await BeginAsync(_sessionOne);
        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7120, 'p')");

        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = _sessionOne, Sql = "SELECT id FROM tx_iso WHERE id = 7120" },
            writer,
            TestServerCallContext.Create());

        Assert.Equal(1, writer.Responses.Sum(response => response.Rows.Count));

        await RollbackAsync(_sessionOne, begin.TransactionId);
    }

    [Fact]
    public async Task UpdateInTransaction_AfterBufferedInsert_MaterializesAndCommits()
    {
        var begin = await BeginAsync(_sessionOne);

        // Buffered INSERT, then an UPDATE forces materialisation (the engine cannot overlay an UPDATE), and the whole
        // thing commits atomically.
        await InsertAsync(_sessionOne, "INSERT INTO tx_iso VALUES (7121, 'old')");
        await InsertAsync(_sessionOne, "UPDATE tx_iso SET v = 'new' WHERE id = 7121");
        await CommitAsync(_sessionOne, begin.TransactionId);

        var sessionTwo = await _fixture.CreateSessionAsync();
        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = sessionTwo, Sql = "SELECT v FROM tx_iso WHERE id = 7121" },
            writer,
            TestServerCallContext.Create());

        Assert.Equal(1, writer.Responses.Sum(response => response.Rows.Count));
    }

    private Task<BeginTxResponse> BeginAsync(string sessionId) =>
        _service.BeginTransaction(
            new BeginTxRequest { SessionId = sessionId, IsolationLevel = IsolationLevel.ReadCommitted },
            TestServerCallContext.Create());

    private Task<CommitTxResponse> CommitAsync(string sessionId, string transactionId) =>
        _service.CommitTransaction(
            new CommitTxRequest { SessionId = sessionId, TransactionId = transactionId },
            TestServerCallContext.Create());

    private Task<RollbackTxResponse> RollbackAsync(string sessionId, string transactionId) =>
        _service.RollbackTransaction(
            new RollbackTxRequest { SessionId = sessionId, TransactionId = transactionId },
            TestServerCallContext.Create());

    private Task<NonQueryResponse> InsertAsync(string sessionId, string sql) =>
        _service.ExecuteNonQuery(
            new NonQueryRequest { SessionId = sessionId, Sql = sql },
            TestServerCallContext.Create());

    private async Task<int> QueryRowCountAsync(string sessionId, string sql)
    {
        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = sessionId, Sql = sql },
            writer,
            TestServerCallContext.Create());

        return writer.Responses.Sum(response => response.Rows.Count);
    }
}
