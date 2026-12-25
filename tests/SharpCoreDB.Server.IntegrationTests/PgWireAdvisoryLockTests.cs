// <copyright file="PgWireAdvisoryLockTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Net.Sockets;
using Npgsql;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #914 on the wire: the PostgreSQL advisory-lock functions through the endpoint, two sessions at a time — the
/// xact forms released on commit, rollback and the statement's end; the session forms held until
/// <c>pg_advisory_unlock</c> or the connection's end; the try forms answered at once and the blocking ones waiting,
/// with the gate's timeout as SQLSTATE 55P03; and none of it behind the database's transaction gate. The follow-up
/// rides along: the two key forms are separate lock spaces, a bound parameter (<c>@key</c> / <c>$1</c>) names the key,
/// and <c>hashtext</c> / <c>hashtextextended</c> are PostgreSQL's hashes.
/// </summary>
public sealed class PgWireAdvisoryLockTests : IAsyncLifetime
{
    private const string Table = "advisory_lock_jobs";

    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsType<bool>(await command.ExecuteScalarAsync(Token));
    }

    private static async Task<bool> UnlockAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsType<bool>(await command.ExecuteScalarAsync(Token));
    }

    private static async Task<bool> TryLockParameterAsync(NpgsqlConnection connection, string sql, object value)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("key", value));
        return Assert.IsType<bool>(await command.ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task TryXactLock_TwoSessions_OneWinsTheOtherAnswersFalse_UntilTheWinnerCommits()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(4242)"));
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4242)"));
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4243)")); // another key: free

        await ExecAsync(first, "COMMIT");
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4242)"));
    }

    [Fact]
    public async Task TryXactLock_OutsideATransaction_LastsForTheStatementOnly()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(4244)"));

        // The statement's implicit transaction ended, so the lock is already gone for the other session.
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4244)"));
    }

    [Fact]
    public async Task XactLock_SecondSessionWaits_UntilTheFirstCommits()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        await ExecAsync(first, "SELECT pg_advisory_xact_lock(4245)");

        var blocked = ExecAsync(second, "SELECT pg_advisory_xact_lock(4245)");
        await Task.Delay(300, Token);
        Assert.False(blocked.IsCompleted, "the second session's lock waits while the first holds the key");

        await ExecAsync(first, "COMMIT");
        await blocked.WaitAsync(TimeSpan.FromSeconds(5), Token);

        // The waiter's own statement-scoped hold ended with its statement: the key is free again.
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4245)"));
    }

    [Fact]
    public async Task XactLock_RollbackReleasesTheKey()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(4246)"));
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4246)"));

        await ExecAsync(first, "ROLLBACK");
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4246)"));
    }

    [Fact]
    public async Task TryXactLock_IsAnsweredWithoutTheTransactionGate()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        await ExecAsync(first, $"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, state TEXT NOT NULL)");
        await ExecAsync(first, $"DELETE FROM {Table} WHERE id = 1");
        await ExecAsync(first, $"INSERT INTO {Table} (id, state) VALUES (1, 'ready')");

        await ExecAsync(first, "BEGIN");
        await ExecAsync(first, $"UPDATE {Table} SET state = 'running' WHERE id = 1"); // the first session now owns the gate

        // The reporter's case: the second session's try answers at once although the first holds the write lock.
        // Behind the gate it would wait for the first session's transaction and then answer true.
        var answered = TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4247)");
        Assert.True(await answered.WaitAsync(TimeSpan.FromSeconds(2), Token), "the try must not wait for the transaction gate");

        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task SessionLock_IsHeldAcrossStatements_UntilUnlocked()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "SELECT pg_advisory_lock(7)");
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_lock(7)"));
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(7)")); // the same key space

        Assert.True(await UnlockAsync(first, "SELECT pg_advisory_unlock(7)"));
        Assert.False(await UnlockAsync(first, "SELECT pg_advisory_unlock(7)"));

        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_lock(7)"));
        await ExecAsync(second, "SELECT pg_advisory_unlock(7)");
    }

    [Fact]
    public async Task SessionLock_IsReleasedWhenTheConnectionCloses()
    {
        var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "SELECT pg_advisory_lock(8)");
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_lock(8)"));

        await first.DisposeAsync(); // the client goes away

        // The server frees the session's locks as the closed connection winds down.
        var acquired = false;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!acquired && DateTime.UtcNow < deadline)
        {
            acquired = await TryLockAsync(second, "SELECT pg_try_advisory_lock(8)");
            if (!acquired)
            {
                await Task.Delay(50, Token);
            }
        }

        Assert.True(acquired);
        await ExecAsync(second, "SELECT pg_advisory_unlock(8)");
    }

    [Fact]
    public async Task TheTwoKeyForms_AreSeparateLockSpaces()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(4248)")); // the bigint key 4248
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(4248)"));

        // PostgreSQL keeps the spaces apart: while 4248 is held, (0, 4248) is free — and so is (1, 4248).
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(0, 4248)"));
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(1, 4248)"));
        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task UnlockingTheOtherFormOfTheSameNumbers_AnswersFalse()
    {
        await using var connection = await OpenAsync();

        Assert.True(await TryLockAsync(connection, "SELECT pg_try_advisory_lock(0, 4247)"));
        Assert.False(await UnlockAsync(connection, "SELECT pg_advisory_unlock(4247)")); // the bigint form is another lock
        Assert.True(await UnlockAsync(connection, "SELECT pg_advisory_unlock(0, 4247)"));
        Assert.False(await UnlockAsync(connection, "SELECT pg_advisory_unlock(0, 4247)"));
    }

    [Fact]
    public async Task ABoundParameter_NamesTheLockKey()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockParameterAsync(first, "SELECT pg_try_advisory_xact_lock(@key)", 4255L));
        Assert.False(await TryLockParameterAsync(second, "SELECT pg_try_advisory_xact_lock(@key)", 4255L));
        Assert.True(await TryLockParameterAsync(second, "SELECT pg_try_advisory_xact_lock(@key)", 4256L));
        await ExecAsync(first, "COMMIT");
        Assert.True(await TryLockParameterAsync(second, "SELECT pg_try_advisory_xact_lock(@key)", 4255L));
    }

    [Fact]
    public async Task HashtextOverAParameter_IsTheSameLockAsItsHashValue()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");

        // hashtext('job-42') is -959650134 on PostgreSQL 18.7: the hash call and that literal name the same lock,
        // and hashtextextended — the 64-bit hash — is another key again.
        Assert.True(await TryLockParameterAsync(first, "SELECT pg_try_advisory_xact_lock(hashtext(@key))", "job-42"));
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(-959650134)"));
        Assert.True(await TryLockParameterAsync(second, "SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))", "job-42"));
        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task Hashtextextended_OfAConcatenation_NamesAKeyPerValue()
    {
        // Issue #914 follow-up, the reporter's finding 1: `hashtextextended('jobs|' || $1 || '|run', 0)` read as one
        // string hashed the expression text, so every value of $1 named the same lock without an error.
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        const string sql = "SELECT pg_try_advisory_lock(hashtextextended('jobs|' || @key || '|run', 0))";
        Assert.True(await TryLockParameterAsync(first, sql, "t1"));
        Assert.False(await TryLockParameterAsync(second, sql, "t1"));   // the same tenant: held by the first session
        Assert.True(await TryLockParameterAsync(second, sql, "t2"));    // another tenant: its own key, free
        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task HashPairs_AndAColumnAlias_AreAnswered()
    {
        // Issue #914 follow-up, the reporter's finding 2: each half of the int4 pair takes hashtext/hashtextextended
        // over a parameter, and `AS "Value"` (what EF Core's SqlQueryRaw<bool> writes) names the answer column.
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        async Task<(string Column, bool Value)> TryPairAsync(NpgsqlConnection connection, string a, string b)
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_try_advisory_xact_lock(hashtext(@a), hashtext(@b)) AS \"Value\"", connection);
            command.Parameters.Add(new NpgsqlParameter("a", a));
            command.Parameters.Add(new NpgsqlParameter("b", b));
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            return (reader.GetName(0), reader.GetBoolean(0));
        }

        await ExecAsync(first, "BEGIN");
        var held = await TryPairAsync(first, "jobs", "t1");
        Assert.Equal("Value", held.Column);
        Assert.True(held.Value);
        Assert.False((await TryPairAsync(second, "jobs", "t1")).Value);
        Assert.True((await TryPairAsync(second, "jobs", "t2")).Value);
        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task UnsupportedArgumentForm_AnswersAnErrorThatNamesTheFunction()
    {
        // The reporter's note: "no such function" is misleading — the function exists and only its arguments differ.
        await using var connection = await OpenAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => TryLockAsync(connection, "SELECT pg_try_advisory_lock(hashtext(upper('x')))"));

        Assert.Equal("42883", error.SqlState);
        Assert.Contains("pg_try_advisory_lock", error.MessageText);
        Assert.Contains("unsupported argument form", error.MessageText);
    }

    [Fact]
    public async Task SharedLocks_Coexist_AndExcludeAnExclusiveHolder()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        await using var third = await OpenAsync();

        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_lock_shared(4260)"));
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_lock_shared(4260)")); // two readers at once
        Assert.False(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4260)"));       // the exclusive hold waits for both

        Assert.True(await UnlockAsync(first, "SELECT pg_advisory_unlock_shared(4260)"));
        Assert.False(await UnlockAsync(second, "SELECT pg_advisory_unlock(4260)"));         // unlock (exclusive) never releases a shared hold
        Assert.False(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4260)"));       // one reader left
        Assert.True(await UnlockAsync(second, "SELECT pg_advisory_unlock_shared(4260)"));
        Assert.True(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4260)"));        // the last reader is gone
        Assert.False(await TryLockAsync(first, "SELECT pg_try_advisory_lock_shared(4260)")); // the exclusive holder excludes a reader
        Assert.True(await UnlockAsync(third, "SELECT pg_advisory_unlock(4260)"));
    }

    [Fact]
    public async Task XactSharedLock_IsHeldUntilTheTransactionEnds()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        await using var third = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        await ExecAsync(second, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock_shared(4261)"));
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock_shared(4261)")); // shared alongside

        // A third session's exclusive try is excluded while the xact-scoped shared holds are alive; the first
        // session's rollback leaves the second's hold standing, and the second's rollback frees the key.
        Assert.False(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4261)"));
        await ExecAsync(first, "ROLLBACK");
        Assert.False(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4261)"));
        await ExecAsync(second, "ROLLBACK");
        Assert.True(await TryLockAsync(third, "SELECT pg_try_advisory_lock(4261)"));
        Assert.True(await UnlockAsync(third, "SELECT pg_advisory_unlock(4261)"));
    }

    [Fact]
    public async Task UnlockAll_ReleasesTheSessionScopedHolds_AndKeepsTheTransactions()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_lock(4262)"));
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_lock_shared(4263)"));
        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(4264)"));

        await ExecAsync(first, "SELECT pg_advisory_unlock_all()");

        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_lock(4262)"));  // the session-scoped exclusive hold is gone
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_lock(4263)"));  // and the shared one too
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_lock(4264)")); // the transaction's hold stays

        await ExecAsync(first, "ROLLBACK");
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_lock(4264)"));
    }

    [Fact]
    public async Task BigintKeys_BeyondIntRange_AreTheirOwnLocks()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "BEGIN");
        Assert.True(await TryLockAsync(first, "SELECT pg_try_advisory_xact_lock(9000000000000000001)"));
        Assert.False(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(9000000000000000001)"));
        Assert.True(await TryLockAsync(second, "SELECT pg_try_advisory_xact_lock(9000000000000000002)"));
        await ExecAsync(first, "ROLLBACK");
    }

    [Fact]
    public async Task BlockingLock_HeldPastTheTimeout_AnswersLockNotAvailable()
    {
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();

        await ExecAsync(first, "SELECT pg_advisory_lock(4249)");

        // The blocking form waits with the gate's timeout and answers the gate's SQLSTATE, not a silent false.
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(second, "SELECT pg_advisory_lock(4249)"));
        Assert.Equal("55P03", error.SqlState);

        await ExecAsync(first, "SELECT pg_advisory_unlock(4249)");
    }

    [Fact]
    public async Task Npgsql_Prepare_DescribesTheAnswerColumn_AndExecuteReturnsIt()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(4254)", connection);
        await command.PrepareAsync(Token);

        Assert.True(Assert.IsType<bool>(await command.ExecuteScalarAsync(Token)));
    }

    [Fact]
    public async Task SimpleQuery_TryAnswersABoolColumn_WithTheSelectOneTag()
    {
        var messages = await RawQueryAsync((stream, cancellationToken) =>
            QueryAsync(stream, "SELECT pg_try_advisory_xact_lock(4251)", cancellationToken));

        var field = Assert.Single(RowDescriptionFields(Assert.Single(messages, static m => m.Type == (byte)'T')));
        Assert.Equal("pg_try_advisory_xact_lock", field.Name);
        Assert.Equal(16, field.TypeOid); // bool

        var cells = DataRowCells(Assert.Single(messages, static m => m.Type == (byte)'D'));
        Assert.Equal("t", System.Text.Encoding.UTF8.GetString(Assert.Single(cells)!));

        var tag = System.Text.Encoding.UTF8.GetString(Assert.Single(messages, static m => m.Type == (byte)'C').Payload);
        Assert.StartsWith("SELECT 1", tag, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SimpleQuery_BlockingLock_AnswersVoidAsAnEmptyTextCell()
    {
        var messages = await RawQueryAsync((stream, cancellationToken) =>
            QueryAsync(stream, "SELECT pg_advisory_xact_lock(4252)", cancellationToken));

        var field = Assert.Single(RowDescriptionFields(Assert.Single(messages, static m => m.Type == (byte)'T')));
        Assert.Equal("pg_advisory_xact_lock", field.Name);
        Assert.Equal(25, field.TypeOid); // text: PostgreSQL prints void as the empty string

        var cells = DataRowCells(Assert.Single(messages, static m => m.Type == (byte)'D'));
        Assert.Equal(string.Empty, System.Text.Encoding.UTF8.GetString(Assert.Single(cells)!));
    }

    [Fact]
    public async Task ExtendedProtocol_DescribeReportsTheBooleanColumn_AndExecuteAnswersIt()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await stream.WriteAsync(ParsePacket(string.Empty, "SELECT pg_try_advisory_xact_lock(4253)"), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', string.Empty), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        var field = Assert.Single(RowDescriptionFields(Assert.Single(messages, static m => m.Type == (byte)'T')));
        Assert.Equal(16, field.TypeOid);

        var cells = DataRowCells(Assert.Single(messages, static m => m.Type == (byte)'D'));
        Assert.Equal("t", System.Text.Encoding.UTF8.GetString(Assert.Single(cells)!));
    }

    [Fact]
    public async Task ExtendedProtocol_PositionalParameter_NamesTheLockKey()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await stream.WriteAsync(ParsePacket(string.Empty, "SELECT pg_try_advisory_xact_lock($1)"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty, "4257"), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        var cells = DataRowCells(Assert.Single(messages, static m => m.Type == (byte)'D'));
        Assert.Equal("t", System.Text.Encoding.UTF8.GetString(Assert.Single(cells)!));
    }

    /// <summary>Runs one raw-protocol conversation and returns what the last statement answered.</summary>
    private Task<List<BackendMessage>> RawQueryAsync(Func<NetworkStream, CancellationToken, Task<List<BackendMessage>>> conversation) =>
        ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await conversation(stream, cancellationToken);
        });
}
