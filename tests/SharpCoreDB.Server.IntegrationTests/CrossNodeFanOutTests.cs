// <copyright file="CrossNodeFanOutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading.Channels;
using global::Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Notifications;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;
using FanOutGrpc = SharpCoreDB.Server.Protocol.NotificationFanOut;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Cross-node notification fan-out tests (epic #1244): TLS/config contract, peer authentication, applying remote
/// events into the local registry, ordering, rollback, reconnect/resume, loop prevention and slow-peer isolation.
/// </summary>
public sealed class CrossNodeFanOutTests : IAsyncLifetime
{
    private const string PeerKey = "integration-peer-secret-32chars!!";
    private const string NodeA = "node-a";
    private const string NodeB = "node-b";

    private readonly TestServerFixture _fixtureA = new() { EnableNotifications = true, NotificationsNodeId = NodeA };
    private readonly TestServerFixture _fixtureB = new() { EnableNotifications = true, NotificationsNodeId = NodeB };
    private CrossNodeFanOutService? _fanOut;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixtureA.InitializeAsync();
        await _fixtureB.InitializeAsync();
        await _fixtureA.ExecuteSetupSqlAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, name TEXT)");
        await _fixtureB.ExecuteSetupSqlAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, name TEXT)");
    }

    public async ValueTask DisposeAsync()
    {
        if (_fanOut is not null)
        {
            await _fanOut.StopAsync(CancellationToken.None);
            _fanOut.Dispose();
        }

        await _fixtureA.DisposeAsync();
        await _fixtureB.DisposeAsync();
    }

    [Fact]
    public void CrossNodeFanOutConfiguration_RejectsPlainHttpAndWeakKey()
    {
        var plainHttp = new CrossNodeFanOutConfiguration
        {
            Enabled = true,
            PeerApiKey = PeerKey,
            Peers = [new PeerNodeConfiguration { Name = "peer", Endpoint = "http://node-b:5001" }],
        };
        Assert.Throws<InvalidOperationException>(plainHttp.Validate);

        var weakKey = new CrossNodeFanOutConfiguration
        {
            Enabled = true,
            PeerApiKey = "short",
            Peers = [new PeerNodeConfiguration { Name = "peer", Endpoint = "https://node-b:5001" }],
        };
        Assert.Throws<InvalidOperationException>(weakKey.Validate);
    }

    [Fact]
    public async Task PeerStream_WrongApiKeyIsRejectedAndLoopEventsAreNotForwarded()
    {
        var service = new NotificationFanOutService(
            _fixtureA.DatabaseRegistry!,
            CreateOptions(NodeA, enableCrossNode: true),
            NullLogger<NotificationFanOutService>.Instance);
        var writer = new TestServerStreamWriter<ChangeNotification>();
        var context = TestServerCallContext.Create(Token, "/sharpcoredb.v1.NotificationFanOut/StreamChanges");

        var denied = await Assert.ThrowsAsync<RpcException>(() => service.StreamChanges(new PeerChangeStreamRequest
        {
            NodeId = NodeB,
            ApiKey = "wrong-secret-0000000000000000",
            Database = "testdb",
        }, writer, context));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);

        var feed = _fixtureA.DatabaseRegistry!.GetDatabase("testdb")!.Changes;
        var external = new ChangeEvent
        {
            Database = "testdb",
            Table = "t",
            Operation = ChangeOperation.Insert,
            CommitSeq = 1,
            PrimaryKey = "external",
            OriginNode = "node-x",
        };
        feed.PublishExternal(external);

        using var cts = new CancellationTokenSource();
        var stream = service.StreamChanges(new PeerChangeStreamRequest
        {
            NodeId = NodeB,
            ApiKey = PeerKey,
            Database = "testdb",
        }, writer, TestServerCallContext.Create(cts.Token, "/sharpcoredb.v1.NotificationFanOut/StreamChanges"));

        await Task.Delay(150, Token);
        await cts.CancelAsync();
        try
        {
            await stream.WaitAsync(TimeSpan.FromSeconds(5), Token);
        }
        catch (OperationCanceledException)
        {
        }

        Assert.DoesNotContain(writer.Responses, n => n.PrimaryKey == "external");
        Assert.DoesNotContain(writer.Responses, n => n.OriginNode == "node-x");
    }

    [Fact]
    public async Task MultiNode_OrdersAndAppliesRemoteEventsToLocalSubscriptions()
    {
        var serviceA = CreateNodeAService();
        var invoker = new LoopbackFanOutInvoker(serviceA);
        _fanOut = StartNodeB(invoker);

        using var subscription = SubscribeLocal(_fixtureB.DatabaseRegistry!.GetDatabase("testdb")!.Changes, "t");
        await WaitUntilAsync(() => IsConnected("testdb"));

        await ExecuteOnNodeAAsync("INSERT INTO t (id, a, name) VALUES (1, 1, 'first')");
        await ExecuteOnNodeAAsync("INSERT INTO t (id, a, name) VALUES (2, 1, 'second')");

        var first = await ReadEventAsync(subscription);
        var second = await ReadEventAsync(subscription);
        Assert.Equal("node-a", first.OriginNode);
        Assert.Equal("1", first.PrimaryKey);
        Assert.Equal("2", second.PrimaryKey);
        Assert.Equal(ChangeOperation.Insert, first.Operation);
        Assert.True(_fanOut.GetMetrics().EventsReceived >= 2);
    }

    [Fact]
    public async Task MultiNode_RolledBackWorkIsNeverForwarded()
    {
        var serviceA = CreateNodeAService();
        var invoker = new LoopbackFanOutInvoker(serviceA);
        _fanOut = StartNodeB(invoker);
        using var subscription = SubscribeLocal(_fixtureB.DatabaseRegistry!.GetDatabase("testdb")!.Changes, "t");
        await WaitUntilAsync(() => IsConnected("testdb"));

        var service = _fixtureA.CreateDatabaseService();
        var begin = await service.BeginTransaction(new BeginTxRequest
        {
            SessionId = _fixtureA.TestSessionId!,
            IsolationLevel = SharpCoreDB.Server.Protocol.IsolationLevel.ReadCommitted,
        }, TestServerCallContext.Create(Token));
        await service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _fixtureA.TestSessionId!,
            TransactionId = begin.TransactionId,
            Sql = "INSERT INTO t (id, a, name) VALUES (9, 1, 'rolled-back')",
        }, TestServerCallContext.Create(Token));
        await service.RollbackTransaction(new RollbackTxRequest
        {
            SessionId = _fixtureA.TestSessionId!,
            TransactionId = begin.TransactionId,
        }, TestServerCallContext.Create(Token));

        await Task.Delay(250, Token);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task MultiNode_ReconnectUsesResumeTokenAndHealsPartition()
    {
        var serviceA = CreateNodeAService();
        var invoker = new LoopbackFanOutInvoker(serviceA)
        {
            TruncateAfterEvents = call => call == 1 ? 1 : null,
        };
        _fanOut = StartNodeB(invoker);
        using var subscription = SubscribeLocal(_fixtureB.DatabaseRegistry!.GetDatabase("testdb")!.Changes, "t");

        await ExecuteOnNodeAAsync("INSERT INTO t (id, a, name) VALUES (11, 1, 'before-partition')");
        var first = await ReadEventAsync(subscription);
        Assert.Equal("11", first.PrimaryKey);

        await WaitUntilAsync(() => invoker.Requests.Count(static request => request.Database == "testdb") >= 2);
        var secondRequest = invoker.Requests.Where(static request => request.Database == "testdb").ElementAt(1);
        Assert.True(secondRequest.ResumeCommitSeq >= first.CommitSeq);
        await WaitUntilAsync(() => IsConnected("testdb"));

        await ExecuteOnNodeAAsync("INSERT INTO t (id, a, name) VALUES (12, 1, 'after-heal')");
        var healed = await ReadEventAsync(subscription);
        Assert.Equal("12", healed.PrimaryKey);
    }

    [Fact]
    public async Task MultiNode_SlowPeerNeverStallsLocalWriter()
    {
        var serviceA = CreateNodeAService();
        var invoker = new LoopbackFanOutInvoker(serviceA);
        _fanOut = StartNodeB(invoker);
        await WaitUntilAsync(() => IsConnected("testdb"));

        // Never read this subscription; fixtureB's queue capacity is 4, so it overflows as remote events arrive.
        using var slowSubscription = SubscribeLocal(_fixtureB.DatabaseRegistry!.GetDatabase("testdb")!.Changes, "t");

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 1; i <= 12; i++)
        {
            await ExecuteOnNodeAAsync($"INSERT INTO t (id, a, name) VALUES ({100 + i}, 1, 'slow-{i}')");
        }

        started.Stop();
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));

        var service = _fixtureA.CreateDatabaseService();
        var localWrite = await service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _fixtureA.TestSessionId!,
            Sql = "INSERT INTO t (id, a, name) VALUES (500, 1, 'writer-unblocked')",
        }, TestServerCallContext.Create(Token));
        Assert.True(localWrite.ExecutionTimeMs >= 0);
    }

    [Fact]
    public async Task MultiNode_DeadPeerDoesNotStallLocalWriterAndRecordsFailure()
    {
        var invoker = new LoopbackFanOutInvoker(serviceA: null)
        {
            FailForCall = _ => new RpcException(new Status(StatusCode.Unavailable, "peer partitioned")),
        };
        _fanOut = StartNodeB(invoker, reconnectDelayMs: 50);
        await WaitUntilAsync(() => _fanOut.GetMetrics().StreamErrors >= 1);

        var service = _fixtureB.CreateDatabaseService();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var response = await service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _fixtureB.TestSessionId!,
            Sql = "INSERT INTO t (id, a, name) VALUES (77, 1, 'local')",
        }, TestServerCallContext.Create(Token));
        stopwatch.Stop();

        Assert.True(response.ExecutionTimeMs >= 0);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(_fanOut.GetMetrics().StreamErrors >= 1);
    }

    private NotificationFanOutService CreateNodeAService() =>
        new(_fixtureA.DatabaseRegistry!, CreateOptions(NodeA, enableCrossNode: true), NullLogger<NotificationFanOutService>.Instance);

    private CrossNodeFanOutService StartNodeB(
        CallInvoker invoker,
        int reconnectDelayMs = 50)
    {
        var options = CreateOptions(NodeB, enableCrossNode: true, peers:
        [
            new PeerNodeConfiguration { Name = "node-a", Endpoint = "https://node-a:5001" },
        ], reconnectDelayMs: reconnectDelayMs);
        var service = new CrossNodeFanOutService(
            _fixtureB.DatabaseRegistry!,
            options,
            NullLogger<CrossNodeFanOutService>.Instance,
            _ => invoker);
        service.StartAsync(Token).GetAwaiter().GetResult();
        return service;
    }

    private bool IsConnected(string database) =>
        _fanOut is not null && _fanOut.GetPeerStatuses().Any(status =>
            status.Database == database && status.Connected);

    private async Task ExecuteOnNodeAAsync(string sql)
    {
        var service = _fixtureA.CreateDatabaseService();
        await service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _fixtureA.TestSessionId!,
            Sql = sql,
        }, TestServerCallContext.Create(Token));
    }

    private static ChangeSubscription SubscribeLocal(ChangeFeed feed, string table)
    {
        return feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "local-subscriber",
            TenantId = "default",
            TableName = table,
        });
    }

    private static async Task<ChangeEvent> ReadEventAsync(ChangeSubscription subscription)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        await subscription.Reader.WaitToReadAsync(cts.Token);
        Assert.True(subscription.Reader.TryRead(out var change));
        return change!;
    }

    private static IOptions<ServerConfiguration> CreateOptions(
        string nodeId,
        bool enableCrossNode,
        List<PeerNodeConfiguration>? peers = null,
        int reconnectDelayMs = 50)
    {
        var configuration = new ServerConfiguration
        {
            ServerName = "CrossNodeTests",
            BindAddress = "127.0.0.1",
            GrpcPort = 0,
            DefaultDatabase = "testdb",
            Databases = [],
            Security = new SecurityConfiguration
            {
                TlsCertificatePath = "dummy.pem",
                TlsPrivateKeyPath = "dummy.key",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
            },
            Notifications = new ChangeNotificationConfiguration
            {
                Enabled = true,
                NodeId = nodeId,
                QueueCapacity = 4,
                RetentionSize = 8,
                HeartbeatSeconds = 1,
                CrossNode = new CrossNodeFanOutConfiguration
                {
                    Enabled = enableCrossNode,
                    PeerApiKey = PeerKey,
                    Peers = peers ?? [],
                    ReconnectDelayMilliseconds = reconnectDelayMs,
                    PeerQueueCapacity = 8,
                },
            },
        };
        return Options.Create(configuration);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Timed out waiting for cross-node condition.");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>
    /// In-process gRPC call invoker that routes the peer streaming RPC straight into a
    /// <see cref="NotificationFanOutService"/>, optionally failing or truncating a stream to simulate a partition.
    /// </summary>
    internal sealed class LoopbackFanOutInvoker(NotificationFanOutService? serviceA) : CallInvoker
    {
        private int _callCount;

        public List<PeerChangeStreamRequest> Requests { get; } = [];

        public Func<int, Exception?>? FailForCall { get; init; }

        public Func<int, int?>? TruncateAfterEvents { get; init; }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method,
            string? host,
            CallOptions options,
            TRequest request)
        {
            if (method.Name != "StreamChanges")
            {
                throw new NotSupportedException($"Unexpected fan-out method '{method.FullName}'.");
            }

            var peerRequest = (PeerChangeStreamRequest)(object)request!;
            var callNumber = Interlocked.Increment(ref _callCount);
            Requests.Add(peerRequest);

            if (FailForCall?.Invoke(callNumber) is { } failure)
            {
                throw failure;
            }

            if (serviceA is null)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "peer unavailable"));
            }

            var channel = Channel.CreateUnbounded<ChangeNotification>();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
            var truncateAfter = TruncateAfterEvents?.Invoke(callNumber);
            var reader = new ChannelResponseStream(channel.Reader, truncateAfter, cts);
            var context = TestServerCallContext.Create(cts.Token, "/sharpcoredb.v1.NotificationFanOut/StreamChanges");

            _ = Task.Run(async () =>
            {
                try
                {
                    await serviceA.StreamChanges(peerRequest, new ChannelServerWriter(channel.Writer), context).ConfigureAwait(false);
                    channel.Writer.TryComplete();
                }
                catch (Exception ex)
                {
                    channel.Writer.TryComplete(ex);
                }
            }, CancellationToken.None);

            return new AsyncServerStreamingCall<TResponse>(
                (IAsyncStreamReader<TResponse>)(object)reader,
                Task.FromResult(new Metadata()),
                static () => Status.DefaultSuccess,
                static () => new Metadata(),
                () => cts.Cancel());
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
            throw new NotSupportedException("Fan-out only uses server streaming.");

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
            throw new NotSupportedException("Fan-out only uses server streaming.");

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options) =>
            throw new NotSupportedException("Fan-out only uses server streaming.");

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
            Method<TRequest, TResponse> method, string? host, CallOptions options) =>
            throw new NotSupportedException("Fan-out only uses server streaming.");
    }

    private sealed class ChannelServerWriter(ChannelWriter<ChangeNotification> writer) : IServerStreamWriter<ChangeNotification>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ChangeNotification message) => writer.WriteAsync(message).AsTask();

        public Task WriteAsync(ChangeNotification message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteAsync(message);
        }
    }

    private sealed class ChannelResponseStream(
        ChannelReader<ChangeNotification> reader,
        int? truncateAfter,
        CancellationTokenSource cts) : IAsyncStreamReader<ChangeNotification>
    {
        private int _delivered;

        public ChangeNotification Current { get; private set; } = default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (truncateAfter is { } limit && _delivered >= limit)
            {
                await cts.CancelAsync();
                return false;
            }

            if (!await reader.WaitToReadAsync(cancellationToken))
            {
                return false;
            }

            if (reader.TryRead(out var item))
            {
                Current = item;
                _delivered++;
                if (truncateAfter is { } limitAfter && _delivered >= limitAfter)
                {
                    // Deliver this item, then end the stream on the next MoveNext call; the reconnect tests
                    // rely on the next request carrying the commit sequence of the delivered event.
                }

                return true;
            }

            return false;
        }
    }
}
