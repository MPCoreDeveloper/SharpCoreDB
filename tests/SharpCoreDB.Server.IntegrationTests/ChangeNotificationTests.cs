// <copyright file="ChangeNotificationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Notifications;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Acceptance tests for the optional change notification service (epic #1230 / feature 023).
/// </summary>
public sealed class ChangeNotificationTests : IAsyncLifetime
{
    private const string SubscribeMethod = "/sharpcoredb.v1.DatabaseService/Subscribe";

    private readonly TestServerFixture _fixture = new() { EnableNotifications = true };
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, name TEXT)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task Subscribe_InsertCommit_ReceivesInsertWithPrimaryKey()
    {
        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
        });

        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (1, 1, 'one')");

        var notification = await WaitForNotificationAsync(writer, static n => !n.ResyncRequired && n.Operation == "Insert");
        Assert.Equal("t", notification.TableName);
        Assert.Equal("1", notification.PrimaryKey);
        Assert.Equal("1", notification.NewValues["id"]);
        Assert.Equal("one", notification.NewValues["name"]);

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task Subscribe_Rollback_ReceivesNothing()
    {
        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
        });

        var begin = await _service.BeginTransaction(new BeginTxRequest
        {
            SessionId = _sessionId,
            IsolationLevel = SharpCoreDB.Server.Protocol.IsolationLevel.ReadCommitted,
        }, TestServerCallContext.Create());
        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (1, 1, 'rolled-back')", begin.TransactionId);
        await _service.RollbackTransaction(new RollbackTxRequest
        {
            SessionId = _sessionId,
            TransactionId = begin.TransactionId,
        }, TestServerCallContext.Create());

        await Task.Delay(300, Token);
        Assert.Empty(DataNotifications(writer));

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task Subscribe_MultiStatementCommit_DeliversInStatementOrder()
    {
        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
        });

        var begin = await _service.BeginTransaction(new BeginTxRequest
        {
            SessionId = _sessionId,
            IsolationLevel = SharpCoreDB.Server.Protocol.IsolationLevel.ReadCommitted,
        }, TestServerCallContext.Create());
        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (1, 1, 'first')", begin.TransactionId);
        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (2, 1, 'second')", begin.TransactionId);
        await _service.CommitTransaction(new CommitTxRequest
        {
            SessionId = _sessionId,
            TransactionId = begin.TransactionId,
        }, TestServerCallContext.Create());

        await WaitUntilAsync(() => DataNotifications(writer).Count >= 2);
        var notifications = DataNotifications(writer);
        Assert.Equal(["1", "2"], notifications.Select(n => n.PrimaryKey));
        Assert.Single(notifications.Select(n => n.CommitSeq).Distinct());

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task SubscribeQuery_PredicatePrefilter_FiltersUnrelatedChange()
    {
        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            Query = "SELECT * FROM t WHERE a = 1",
        });

        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (1, 2, 'unrelated')");
        await Task.Delay(300, Token);
        Assert.Empty(DataNotifications(writer));

        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (2, 1, 'matching')");
        var notification = await WaitForNotificationAsync(writer, static n => !n.ResyncRequired && n.Operation == "Insert");
        Assert.Equal("2", notification.PrimaryKey);

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task Subscribe_Unauthorized_IsRejected()
    {
        var writer = new TestServerStreamWriter<ChangeNotification>();
        var request = new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
            DatabaseName = "master",
        };

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            _service.Subscribe(request, writer, TestServerCallContext.Create(Token, SubscribeMethod)));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);

        var missing = await Assert.ThrowsAsync<RpcException>(() =>
            _service.Subscribe(new SubscribeRequest { SessionId = "missing", TableName = "t" }, writer, TestServerCallContext.Create(Token, SubscribeMethod)));
        Assert.Equal(StatusCode.Unauthenticated, missing.StatusCode);
    }

    [Fact]
    public async Task Subscribe_Disconnect_RemovesRegistryEntry()
    {
        var changes = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Changes;
        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
        });
        Assert.Equal(1, changes.ActiveSubscriptionCount);

        await _service.Disconnect(new DisconnectRequest { SessionId = _sessionId }, TestServerCallContext.Create());
        Assert.Equal(0, changes.ActiveSubscriptionCount);

        var replacementSession = await _fixture.CreateSessionAsync();
        var response = await _service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = replacementSession,
            Sql = "INSERT INTO t (id, a, name) VALUES (1, 1, 'after-disconnect')",
        }, TestServerCallContext.Create());
        Assert.True(response.ExecutionTimeMs >= 0);

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task Subscribe_ResumeWithinRetention_ReplaysMissed()
    {
        var table = "resume_t";
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE resume_t (id INTEGER PRIMARY KEY, a INTEGER, name TEXT)");
        var changes = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Changes;

        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (1, 1, 'first')");
        var resumeFrom = changes.CurrentCommitSequence;
        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (2, 1, 'second')");
        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (3, 1, 'third')");

        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
            ResumeCommitSeq = resumeFrom,
        });

        await WaitUntilAsync(() => DataNotifications(writer).Count >= 2);
        var replayed = DataNotifications(writer);
        Assert.Equal(["2", "3"], replayed.Select(n => n.PrimaryKey));

        await ExecuteAsync("INSERT INTO t (id, a, name) VALUES (4, 1, 'live')");
        await WaitUntilAsync(() => DataNotifications(writer).Count >= 3);
        Assert.Equal("4", DataNotifications(writer)[2].PrimaryKey);

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task Subscribe_ResumeBeyondRetention_EmitsResyncRequired()
    {
        var changes = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Changes;
        for (var i = 1; i <= 10; i++)
        {
            await ExecuteAsync($"INSERT INTO t (id, a, name) VALUES ({i}, 1, 'row-{i}')");
        }

        var (stream, writer, cts) = await OpenSubscriptionAsync(new SubscribeRequest
        {
            SessionId = _sessionId,
            TableName = "t",
            ResumeCommitSeq = 1,
        });

        await WaitUntilAsync(() => writer.Responses.Any(static n => n.ResyncRequired));
        var notification = writer.Responses.First(static n => n.ResyncRequired);
        Assert.Equal("ResyncRequired", notification.Operation);
        Assert.True(notification.ResyncRequired);

        await StopStreamAsync(stream, cts);
    }

    [Fact]
    public async Task ServerRestart_DropsSubscriptions()
    {
        var before = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            RetentionSize = 8,
            NodeId = "node-before",
        });
        using var subscription = before.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
        });
        before.PublishCommitted("default", [new CapturedChange
        {
            Table = "t",
            Operation = ChangeOperation.Insert,
            PrimaryKey = "1",
        }]);
        Assert.Equal(1, before.ActiveSubscriptionCount);

        var after = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            RetentionSize = 8,
            NodeId = "node-after",
        });
        Assert.Equal(0, after.ActiveSubscriptionCount);
        Assert.Equal(0, after.GetMetrics().RetainedEvents);

        using var resumed = after.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
            ResumeCommitSeq = 1,
        });
        Assert.True(resumed.ConsumeResyncRequired());
    }

    [Fact]
    public async Task BackpressureSlowSubscriber_NeverBlocksWriterAndSignalsResync()
    {
        var feed = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            QueueCapacity = 1,
            RetentionSize = 8,
            BackpressurePolicy = ChangeBackpressurePolicy.DropAndResync,
            NodeId = "node-a",
        });
        using var subscription = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
        });

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 1; i <= 5; i++)
        {
            feed.PublishCommitted("default", [new CapturedChange
            {
                Table = "t",
                Operation = ChangeOperation.Insert,
                PrimaryKey = i.ToString(),
            }]);
        }

        started.Stop();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1));
        Assert.True(subscription.ConsumeResyncRequired());
        Assert.True(feed.GetMetrics().Dropped >= 4);
        Assert.True(feed.GetMetrics().ResyncRequired >= 1);
        Assert.Equal(1, feed.ActiveSubscriptionCount);
        Assert.True(subscription.Reader.TryRead(out var first));
        Assert.Equal("1", first.PrimaryKey);
    }

    [Fact]
    public async Task BackpressureDisconnectPolicy_RemovesDisconnectedSubscriber()
    {
        var feed = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            QueueCapacity = 1,
            RetentionSize = 8,
            BackpressurePolicy = ChangeBackpressurePolicy.Disconnect,
            NodeId = "node-a",
        });
        using var subscription = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
        });

        feed.PublishCommitted("default", [new CapturedChange
        {
            Table = "t",
            Operation = ChangeOperation.Insert,
            PrimaryKey = "1",
        }]);
        feed.PublishCommitted("default", [new CapturedChange
        {
            Table = "t",
            Operation = ChangeOperation.Insert,
            PrimaryKey = "2",
        }]);

        Assert.True(subscription.IsDisconnected);
        Assert.Equal(0, feed.ActiveSubscriptionCount);
        Assert.Equal(1, feed.GetMetrics().Dropped);
    }

    [Fact]
    public async Task CrossNodeFanOut_IgnoresOwnOriginAndDeduplicatesExternalEvents()
    {
        var feed = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            RetentionSize = 16,
            NodeId = "node-a",
        });
        using var subscription = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
        });

        var external = new ChangeEvent
        {
            Database = "testdb",
            Table = "t",
            Operation = ChangeOperation.Insert,
            CommitSeq = 42,
            PrimaryKey = "7",
            OriginNode = "node-b",
        };

        Assert.False(feed.PublishExternal(external with { OriginNode = "node-a" }));
        Assert.True(feed.PublishExternal(external));
        Assert.False(feed.PublishExternal(external));

        Assert.True(subscription.Reader.TryRead(out var delivered));
        Assert.Equal("node-b", delivered.OriginNode);
        Assert.Equal("7", delivered.PrimaryKey);
        Assert.False(subscription.Reader.TryRead(out _));
        Assert.Equal(1, feed.GetMetrics().Published);
    }

    [Fact]
    public async Task PgAutoNotify_PublishesChangePayloadToTableChannel()
    {
        var feed = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            PgAutoNotify = true,
            NodeId = "node-a",
        });
        var bus = new NotificationBus();
        using var session = bus.Attach("listener");
        session.Listen("scdb_changes_orders");

        feed.PublishCommitted("default",
        [
            new CapturedChange
            {
                Table = "orders",
                Operation = ChangeOperation.Insert,
                PrimaryKey = "9",
            },
        ], bus);

        Assert.True(session.Reader.TryRead(out var notification));
        Assert.Equal("scdb_changes_orders", notification.Channel);
        Assert.Contains("\"table\":\"orders\"", notification.Payload, StringComparison.Ordinal);
        Assert.Contains("\"primary_key\":\"9\"", notification.Payload, StringComparison.Ordinal);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task PgListen_InsertCommit_ReceivesAutoNotifyOnTableChannel()
    {
        await using var server = new NpgsqlLoopbackServer(_fixture);
        await using var listener = new Npgsql.NpgsqlConnection(server.ConnectionString);
        await listener.OpenAsync(Token);
        var received = new TaskCompletionSource<(string Channel, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Notification += (_, args) => received.TrySetResult((args.Channel, args.Payload));

        await using (var listen = new Npgsql.NpgsqlCommand("LISTEN scdb_changes_t", listener))
        {
            await listen.ExecuteNonQueryAsync(Token);
        }

        await using var writer = new Npgsql.NpgsqlConnection(server.ConnectionString);
        await writer.OpenAsync(Token);
        await using (var insert = new Npgsql.NpgsqlCommand("INSERT INTO t (id, a, name) VALUES (77, 1, 'pg')", writer))
        {
            await insert.ExecuteNonQueryAsync(Token);
        }

        // Npgsql drains the socket and raises Notification events while a command round-trips.
        await using (var probe = new Npgsql.NpgsqlCommand("SELECT 1", listener))
        {
            _ = await probe.ExecuteScalarAsync(Token);
        }

        var notification = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("scdb_changes_t", notification.Channel);
        Assert.Contains("\"primary_key\":\"77\"", notification.Payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DdlChange_RemovesSubscriptionsForAffectedTable()
    {
        var feed = new ChangeFeed("testdb", new ChangeNotificationConfiguration
        {
            Enabled = true,
            RetentionSize = 8,
            NodeId = "node-a",
        });
        using var subscription = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "t",
        });
        using var other = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "s1",
            TableName = "other",
        });

        feed.PublishCommitted("default", [new CapturedChange
        {
            Table = "t",
            Operation = ChangeOperation.Ddl,
        }]);

        Assert.Equal(1, feed.ActiveSubscriptionCount);
        Assert.True(subscription.IsDisconnected);
        Assert.False(other.IsDisconnected);
        await Task.CompletedTask;
    }

    private async Task ExecuteAsync(string sql, string? transactionId = null)
    {
        await _service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _sessionId,
            Sql = sql,
            TransactionId = transactionId ?? string.Empty,
        }, TestServerCallContext.Create(Token));
    }

    private async Task<(Task Stream, TestServerStreamWriter<ChangeNotification> Writer, CancellationTokenSource Cts)> OpenSubscriptionAsync(
        SubscribeRequest request)
    {
        var changes = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Changes;
        var beforeCount = changes.ActiveSubscriptionCount;
        var cts = new CancellationTokenSource();
        var writer = new TestServerStreamWriter<ChangeNotification>();
        var stream = _service.Subscribe(request, writer, TestServerCallContext.Create(cts.Token, SubscribeMethod));
        await WaitUntilAsync(() => changes.ActiveSubscriptionCount > beforeCount);
        return (stream, writer, cts);
    }

    private static async Task StopStreamAsync(Task stream, CancellationTokenSource cts)
    {
        await cts.CancelAsync();
        try
        {
            await stream.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
        {
        }

        cts.Dispose();
    }

    private static List<ChangeNotification> DataNotifications(TestServerStreamWriter<ChangeNotification> writer) =>
        writer.Responses
            .Where(static n => !n.ResyncRequired && n.Operation is not ("Heartbeat" or "ResyncRequired") && !string.IsNullOrEmpty(n.Operation))
            .ToList();

    private static async Task<ChangeNotification> WaitForNotificationAsync(
        TestServerStreamWriter<ChangeNotification> writer,
        Func<ChangeNotification, bool> predicate)
    {
        await WaitUntilAsync(() => writer.Responses.Any(predicate));
        return writer.Responses.First(predicate);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for change notification condition.");
            }

            await Task.Delay(10);
        }
    }
}
