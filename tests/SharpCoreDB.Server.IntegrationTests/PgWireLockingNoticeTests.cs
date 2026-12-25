// <copyright file="PgWireLockingNoticeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Net.Sockets;
using System.Text;
using Npgsql;
using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #912: the PostgreSQL-wire endpoint drops row-locking clauses (<c>FOR UPDATE</c>, <c>SKIP LOCKED</c>, …) and
/// runs a locking statement as a write on the database's single transaction gate. That is safe and documented, but it
/// was silent, so a job-queue worker written around <c>SKIP LOCKED</c> meaning "several workers claim different rows"
/// got one worker at a time and no signal at all. A dropped clause now sends a <c>NoticeResponse</c> that says what
/// actually happened, gated on the session's <c>client_min_messages</c>, once per statement.
/// </summary>
public sealed class PgLockingNoticeTextTests
{
    [Theory]
    [InlineData("SELECT id FROM jobs", false)]
    [InlineData("SELECT id FROM jobs FOR UPDATE", true)]
    [InlineData("SELECT id FROM jobs FOR NO KEY UPDATE", true)]
    [InlineData("SELECT id FROM jobs FOR SHARE", true)]
    [InlineData("SELECT id FROM jobs FOR KEY SHARE", true)]
    [InlineData("SELECT id FROM jobs FOR UPDATE NOWAIT", true)]
    [InlineData("SELECT id FROM jobs FOR UPDATE SKIP LOCKED", true)]
    [InlineData("SELECT id FROM jobs WHERE id = 4 FOR UPDATE NOWAIT", true)]
    [InlineData("UPDATE jobs SET state = 'running' WHERE id IN (SELECT id FROM jobs FOR UPDATE SKIP LOCKED)", true)]
    [InlineData("SELECT id FROM jobs WHERE state = 'ready' -- FOR UPDATE is only a comment here", false)]
    [InlineData("SELECT id FROM jobs WHERE state = 'FOR UPDATE'", false)]
    public void RewriteWithOutcome_ReportsWhetherALockingClauseWasDropped(string sql, bool locksRows)
    {
        _ = PgWireSql.RewriteWithOutcome(sql, out var outcome);

        Assert.Equal(locksRows, outcome.LocksRows);
        Assert.Equal(locksRows, outcome.DroppedLockingClause);
    }

    [Fact]
    public void RewriteWithOutcome_ForSkipLocked_DropsTheClauseAndReportsIt()
    {
        var rewritten = PgWireSql.RewriteWithOutcome("SELECT id FROM jobs ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED", out var outcome);

        Assert.Equal("SELECT id FROM jobs ORDER BY id LIMIT 2", rewritten);
        Assert.True(outcome.LocksRows);
        Assert.Equal(["FOR UPDATE SKIP LOCKED"], outcome.LockingClauses);
    }

    [Fact]
    public void RewriteWithOutcome_InsideASubquery_ReportsTheNestedClause()
    {
        // The reporter's claim-in-one-statement shape: the clause sits inside the subquery, not at the end of a SELECT.
        var rewritten = PgWireSql.RewriteWithOutcome(
            "UPDATE jobs SET state = 'running' WHERE id IN (SELECT id FROM jobs WHERE state = 'ready' FOR UPDATE SKIP LOCKED)",
            out var outcome);

        Assert.Equal("UPDATE jobs SET state = 'running' WHERE id IN (SELECT id FROM jobs WHERE state = 'ready')", rewritten);
        Assert.Equal(["FOR UPDATE SKIP LOCKED"], outcome.LockingClauses);
    }

    [Fact]
    public void RewriteWithOutcome_TwoClauses_ReportsBoth()
    {
        _ = PgWireSql.RewriteWithOutcome(
            "SELECT id FROM jobs WHERE id IN (SELECT id FROM jobs FOR UPDATE) FOR SHARE",
            out var outcome);

        Assert.Equal(["FOR UPDATE", "FOR SHARE"], outcome.LockingClauses);
    }

    [Fact]
    public void LockingNoticeText_ForSkipLocked_SaysWhatHappenedAndNotThatRowsWereSkipped()
    {
        _ = PgWireSql.RewriteWithOutcome("SELECT id FROM jobs FOR UPDATE SKIP LOCKED", out var outcome);

        var text = PgWireSql.LockingNoticeText(outcome);

        Assert.Equal(
            "FOR UPDATE SKIP LOCKED is not supported; the statement runs as a write and takes the database write lock, so statements serialize.",
            text);
        Assert.DoesNotContain("skipped", text!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LockingNoticeText_WithoutALockingClause_IsNull()
    {
        _ = PgWireSql.RewriteWithOutcome("SELECT id FROM jobs", out var outcome);

        Assert.Null(PgWireSql.LockingNoticeText(outcome));
    }

    [Fact]
    public void LockingNoticeText_TwoClauses_IsOneMessageNamingBoth()
    {
        _ = PgWireSql.RewriteWithOutcome(
            "SELECT id FROM jobs WHERE id IN (SELECT id FROM jobs FOR UPDATE) FOR SHARE",
            out var outcome);

        var text = PgWireSql.LockingNoticeText(outcome);

        Assert.StartsWith("FOR UPDATE, FOR SHARE is not supported;", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LockingNoticeText_TwoOfTheSameClause_NamesItOnce()
    {
        // "One notice per statement, not per clause" — a clause repeated in a subquery and at the end is named once.
        _ = PgWireSql.RewriteWithOutcome(
            "SELECT id FROM jobs WHERE id IN (SELECT id FROM jobs FOR UPDATE) FOR UPDATE",
            out var outcome);

        var text = PgWireSql.LockingNoticeText(outcome);

        Assert.Equal(
            "FOR UPDATE is not supported; the statement runs as a write and takes the database write lock, so statements serialize.",
            text);
    }

    [Fact]
    public void LockingNoticeText_Nowait_SaysTheStatementMayWait()
    {
        // A client that wrote NOWAIT asked for an error instead of a wait; the dropped clause can make it wait.
        _ = PgWireSql.RewriteWithOutcome("SELECT id FROM jobs WHERE id = 4 FOR UPDATE NOWAIT", out var outcome);

        var text = PgWireSql.LockingNoticeText(outcome);

        Assert.Contains("NOWAIT is dropped with it: the statement may wait", text, StringComparison.Ordinal);
    }
}

/// <summary>
/// Issue #912 on the wire: the <c>NoticeResponse</c> a dropped row-locking clause sends, its position in the reply,
/// and the <c>client_min_messages</c> gate — over the simple and the extended protocol, plus the same statement through
/// Npgsql (the driver a PostgreSQL client actually uses).
/// </summary>
public sealed class PgWireLockingNoticeTests : IAsyncLifetime
{
    private const string SkipLockedNotice =
        "FOR UPDATE SKIP LOCKED is not supported; the statement runs as a write and takes the database write lock, so statements serialize.";

    private const string Table = "lock_notice_jobs";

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

    [Fact]
    public async Task SimpleQuery_LockingClause_ReturnsTheRowsAndOneNoticeBeforeRowDescription()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            return await QueryAsync(stream, $"SELECT id FROM {Table} WHERE state = 'ready' ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED", cancellationToken);
        });

        var noticed = Assert.Single(messages, static m => m.Type == (byte)'N');
        Assert.Equal(SkipLockedNotice, NoticeMessage(noticed));

        Assert.Equal(2, messages.Count(static m => m.Type == (byte)'D'));
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'T'), "the notice must arrive before RowDescription");
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'D'), "the notice must arrive before the rows");
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'C'), "the notice must arrive before CommandComplete");
    }

    [Fact]
    public async Task SimpleQuery_NoMatchingRow_StillSendsTheNoticeBeforeCommandComplete()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            return await QueryAsync(stream, $"SELECT id FROM {Table} WHERE id = 99 FOR UPDATE", cancellationToken);
        });

        Assert.Equal(
            "FOR UPDATE is not supported; the statement runs as a write and takes the database write lock, so statements serialize.",
            NoticeMessage(Assert.Single(messages, static m => m.Type == (byte)'N')));
        Assert.DoesNotContain(messages, static m => m.Type == (byte)'D');
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'C'));
    }

    [Fact]
    public async Task SimpleQuery_WithoutALockingClause_SendsNoNotice()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            return await QueryAsync(stream, $"SELECT id FROM {Table} ORDER BY id", cancellationToken);
        });

        Assert.DoesNotContain(messages, static m => m.Type == (byte)'N');
        Assert.Equal(4, messages.Count(static m => m.Type == (byte)'D'));
    }

    [Fact]
    public async Task SimpleQuery_ClientMinMessagesWarning_SuppressesTheNotice_AndNoticeBringsItBack()
    {
        var (suppressed, restored) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await SeedJobsAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "SET client_min_messages = warning", cancellationToken);
            var withoutNotice = await QueryAsync(stream, $"SELECT id FROM {Table} FOR UPDATE SKIP LOCKED", cancellationToken);
            _ = await QueryAsync(stream, "SET client_min_messages = notice", cancellationToken);
            var withNotice = await QueryAsync(stream, $"SELECT id FROM {Table} FOR UPDATE SKIP LOCKED", cancellationToken);
            return (withoutNotice, withNotice);
        });

        Assert.DoesNotContain(suppressed, static m => m.Type == (byte)'N');
        Assert.Equal(4, suppressed.Count(static m => m.Type == (byte)'D'));
        Assert.Equal(SkipLockedNotice, NoticeMessage(Assert.Single(restored, static m => m.Type == (byte)'N')));
    }

    [Fact]
    public async Task SimpleQuery_ClientMinMessagesError_SuppressesTheNotice()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "SET client_min_messages = error", cancellationToken);
            return await QueryAsync(stream, $"SELECT id FROM {Table} FOR UPDATE SKIP LOCKED", cancellationToken);
        });

        Assert.DoesNotContain(messages, static m => m.Type == (byte)'N');
    }

    [Fact]
    public async Task SimpleQuery_TwoLockingClauses_SendsOneNoticeNamingBoth()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);

            // One clause in the subquery, one at the end of the statement.
            return await QueryAsync(
                stream,
                $"SELECT id FROM {Table} WHERE id IN (SELECT id FROM {Table} WHERE id = 1 FOR UPDATE) FOR SHARE",
                cancellationToken);
        });

        var noticed = Assert.Single(messages, static m => m.Type == (byte)'N');
        Assert.StartsWith("FOR UPDATE, FOR SHARE is not supported;", NoticeMessage(noticed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SimpleQuery_Nowait_NoticeSaysTheStatementMayWait()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            return await QueryAsync(stream, $"SELECT id FROM {Table} WHERE id = 4 FOR UPDATE NOWAIT", cancellationToken);
        });

        var notice = NoticeMessage(Assert.Single(messages, static m => m.Type == (byte)'N'));
        Assert.StartsWith("FOR UPDATE NOWAIT is not supported;", notice, StringComparison.Ordinal);
        Assert.Contains("the statement may wait", notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtendedProtocol_LockingClause_SendsOneNoticeBeforeTheRowsAndCommandComplete()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);

            // Parse/Bind/Execute/Sync: the extended Execute sends rows only, so no RowDescription is expected here.
            await stream.WriteAsync(ParsePacket(string.Empty, $"SELECT id FROM {Table} ORDER BY id LIMIT 2 FOR UPDATE SKIP LOCKED"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        var noticed = Assert.Single(messages, static m => m.Type == (byte)'N');
        Assert.Equal(SkipLockedNotice, NoticeMessage(noticed));
        Assert.Equal(2, messages.Count(static m => m.Type == (byte)'D'));
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'D'), "the notice must arrive before the first DataRow");
        Assert.True(IndexOf(messages, 'N') < IndexOf(messages, 'C'), "the notice must arrive before CommandComplete");
    }

    [Fact]
    public async Task ExtendedProtocol_ClientMinMessagesWarning_SuppressesTheNotice()
    {
        var messages = await RawQueryAsync(async (stream, cancellationToken) =>
        {
            await SeedJobsAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "SET client_min_messages = warning", cancellationToken);
            await stream.WriteAsync(ParsePacket(string.Empty, $"SELECT id FROM {Table} FOR UPDATE SKIP LOCKED"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

        Assert.DoesNotContain(messages, static m => m.Type == (byte)'N');
        Assert.Equal(4, messages.Count(static m => m.Type == (byte)'D'));
    }

    [Fact]
    public async Task Npgsql_LockingClause_RaisesTheNoticeOnTheConnection()
    {
        // The driver a PostgreSQL client actually uses surfaces a NoticeResponse as NpgsqlConnection.Notice.
        await using var connection = new NpgsqlConnection(_server!.ConnectionString);
        List<string> notices = [];
        connection.Notice += (_, args) => notices.Add(args.Notice.MessageText);
        await connection.OpenAsync(Token);

        await using (var create = new NpgsqlCommand($"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, state TEXT NOT NULL, worker TEXT)", connection))
        {
            await create.ExecuteNonQueryAsync(Token);
        }

        await using (var seed = new NpgsqlCommand($"INSERT INTO {Table} VALUES (91, 'ready', NULL) ON CONFLICT (id) DO NOTHING", connection))
        {
            await seed.ExecuteNonQueryAsync(Token);
        }

        notices.Clear();
        await using (var query = new NpgsqlCommand($"SELECT id FROM {Table} WHERE id = 91 FOR UPDATE SKIP LOCKED", connection))
        {
            await using var reader = await query.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal(91L, reader.GetInt64(0));
        }

        Assert.Contains(SkipLockedNotice, notices);
    }

    /// <summary>Runs one raw-protocol conversation and returns what the last statement answered.</summary>
    private Task<List<BackendMessage>> RawQueryAsync(Func<NetworkStream, CancellationToken, Task<List<BackendMessage>>> conversation) =>
        ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await conversation(stream, cancellationToken);
        });

    /// <summary>Creates the jobs table and puts four ready rows in it.</summary>
    private static async Task SeedJobsAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, $"CREATE TABLE IF NOT EXISTS {Table} (id INTEGER PRIMARY KEY, state TEXT NOT NULL, worker TEXT)", cancellationToken);
        _ = await QueryAsync(stream, $"DELETE FROM {Table}", cancellationToken);
        _ = await QueryAsync(stream, $"INSERT INTO {Table} VALUES (1, 'ready', NULL), (2, 'ready', NULL), (3, 'ready', NULL), (4, 'ready', NULL)", cancellationToken);
    }

    /// <summary>The text of a NoticeResponse: its <c>M</c> field.</summary>
    private static string NoticeMessage(BackendMessage message)
    {
        Assert.Equal((byte)'N', message.Type);
        var payload = message.Payload;
        var offset = 0;
        while (offset < payload.Length && payload[offset] != 0)
        {
            var code = (char)payload[offset++];
            var end = Array.IndexOf(payload, (byte)0, offset);
            var value = Encoding.UTF8.GetString(payload, offset, end - offset);
            if (code == 'M')
            {
                return value;
            }

            offset = end + 1;
        }

        throw new Xunit.Sdk.XunitException("NoticeResponse carried no M field.");
    }

    /// <summary>The index of the first message of <paramref name="type"/> in the reply.</summary>
    private static int IndexOf(List<BackendMessage> messages, char type) => messages.FindIndex(m => m.Type == (byte)type);
}
