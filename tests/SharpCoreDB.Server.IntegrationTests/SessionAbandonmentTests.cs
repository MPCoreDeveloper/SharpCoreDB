// <copyright file="SessionAbandonmentTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #563 — an abandoned session must not keep the storage transaction open.
/// <para>
/// The storage transaction lives on the shared <c>Database</c>, not on the session, so any removal path that
/// dropped the session without rolling the transaction back left the whole process in batch mode and made
/// every later <c>BeginTransaction</c> fail with <c>"Batch update already active."</c>. On the pre-fix sources
/// each of these tests fails: <see cref="SharpCoreDB.Server.Core.SessionManager.RemoveSessionAsync"/> only
/// nulled the session's transaction id.
/// </para>
/// </summary>
public sealed class SessionAbandonmentTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task RemoveSessionAsync_WithActiveTransaction_AllowsNewTransactionFromFreshSession()
    {
        // A client crashes / is killed: the session is removed without Commit, Rollback or Disconnect.
        await BeginOnAsync(_sessionId);
        await _fixture.SessionManager!.RemoveSessionAsync(_sessionId, CancellationToken.None);

        // A fresh client gets its own session and must be able to begin a transaction.
        var freshSessionId = await _fixture.CreateSessionAsync();
        var response = await BeginOnAsync(freshSessionId);

        Assert.False(string.IsNullOrWhiteSpace(response.TransactionId));
    }

    [Fact]
    public async Task CleanupExpiredSessions_WithAbandonedTransaction_ReleasesIt()
    {
        // The reaper path: the client is gone, so nothing calls Disconnect. The expiry sweep is what
        // eventually reclaims the session, and it must release the storage transaction it removes.
        await BeginOnAsync(_sessionId);

        var session = (await _fixture.SessionManager!.GetSessionAsync(_sessionId))!;
        session.LastActivity = DateTimeOffset.UtcNow.AddHours(-1); // past the 30-minute window

        await _fixture.SessionManager.CleanupExpiredSessionsAsync(TimeSpan.FromMinutes(30));

        var freshSessionId = await _fixture.CreateSessionAsync();
        var response = await BeginOnAsync(freshSessionId);

        Assert.False(string.IsNullOrWhiteSpace(response.TransactionId));
    }

    [Fact]
    public async Task RemoveSessionAsync_WithActiveTransaction_ClearsTheBatchFlag()
    {
        await BeginOnAsync(_sessionId);

        await _fixture.SessionManager!.RemoveSessionAsync(_sessionId, CancellationToken.None);

        var database = _fixture.DatabaseRegistry!.GetDatabase("testdb")!;
        await using var connection = await database.GetConnectionAsync(CancellationToken.None);
        Assert.False(connection.Database.IsBatchUpdateActive);
    }

    [Fact]
    public async Task RemovingAnIdleSession_DoesNotRollBackAnotherSessionsTransaction()
    {
        // GHSA-3hcr-9fw7-824h: a session that began a transaction but never wrote owns nothing. Removing it while
        // another session owns the storage transaction must not roll the owner's writes back, and the owner's commit
        // must keep them.
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS ghsa_tx (id INTEGER, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO ghsa_tx VALUES (1, 'before')");

        var writerSession = await _fixture.CreateSessionAsync();
        var idleSession = await _fixture.CreateSessionAsync();

        // The idle session begins a transaction and writes nothing, so it owns no storage transaction.
        await BeginOnAsync(idleSession);

        // The writer begins and writes, taking ownership of the storage transaction.
        var writerBegin = await BeginOnAsync(writerSession);
        await _service.ExecuteNonQuery(
            new NonQueryRequest { SessionId = writerSession, Sql = "UPDATE ghsa_tx SET v = 'after' WHERE id = 1" },
            TestServerCallContext.Create());

        // Removing the idle session must not roll back the writer's open transaction.
        await _fixture.SessionManager!.RemoveSessionAsync(idleSession, CancellationToken.None);

        // The writer's commit reports success and its write survives.
        var commit = await _service.CommitTransaction(
            new CommitTxRequest { SessionId = writerSession, TransactionId = writerBegin.TransactionId },
            TestServerCallContext.Create());
        Assert.True(commit.Success);

        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = writerSession, Sql = "SELECT v FROM ghsa_tx WHERE id = 1" },
            writer,
            TestServerCallContext.Create());

        var rows = writer.Responses.SelectMany(response => response.Rows).ToList();
        var row = Assert.Single(rows);
        var value = Assert.Single(row.Values);
        Assert.Equal("after", value.StringValue);
    }

    private async Task<BeginTxResponse> BeginOnAsync(string sessionId)
    {
        return await _service.BeginTransaction(
            new BeginTxRequest
            {
                SessionId = sessionId,
                IsolationLevel = IsolationLevel.ReadCommitted,
            },
            TestServerCallContext.Create());
    }
}
