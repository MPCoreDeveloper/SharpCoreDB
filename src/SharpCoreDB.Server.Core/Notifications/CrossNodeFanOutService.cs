// <copyright file="CrossNodeFanOutService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Notifications;

using System.Net;
using System.Net.Http;
using global::Grpc.Core;
using global::Grpc.Net.Client;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Protocol;
using FanOutGrpc = SharpCoreDB.Server.Protocol.NotificationFanOut;

/// <summary>Metrics snapshot for cross-node notification fan-out (epic #1244).</summary>
public sealed record CrossNodeFanOutMetrics
{
    /// <summary>Gets the configured peer count.</summary>
    public int ConfiguredPeers { get; init; }
    /// <summary>Gets the number of currently connected peer/database streams.</summary>
    public int ConnectedStreams { get; init; }
    /// <summary>Gets total remote events accepted into local feeds.</summary>
    public long EventsReceived { get; init; }
    /// <summary>Gets total remote events rejected as duplicates or self-origin loops.</summary>
    public long EventsDuplicates { get; init; }
    /// <summary>Gets the maximum observed resume lag per stream.</summary>
    public long MaxResumeLag { get; init; }
    /// <summary>Gets total resync-required signals emitted by peers.</summary>
    public long ResyncRequired { get; init; }
    /// <summary>Gets total stream failures/reconnects.</summary>
    public long StreamErrors { get; init; }
    /// <summary>Gets the last stream error, if any.</summary>
    public string? LastError { get; init; }
    /// <summary>Gets the UTC time of the last stream error.</summary>
    public DateTimeOffset? LastErrorUtc { get; init; }
}

/// <summary>Per peer/database stream status used by diagnostics and tests.</summary>
public sealed record CrossNodePeerStatus(
    string Peer,
    string Database,
    bool Connected,
    long ResumeCommitSeq,
    long EventsReceived,
    long EventsDuplicates,
    long StreamErrors);

/// <summary>
/// Background fan-out service: each node pulls the locally committed changes of every configured peer over
/// an authenticated TLS gRPC stream, applies them to the matching local database's change feed and reconnects
/// using the last observed remote commit sequence as the resume token. The feature is off by default.
/// </summary>
public sealed class CrossNodeFanOutService : BackgroundService
{
    private readonly DatabaseRegistry _databaseRegistry;
    private readonly ServerConfiguration _configuration;
    private readonly CrossNodeFanOutConfiguration _crossNode;
    private readonly ChangeNotificationConfiguration _notifications;
    private readonly ILogger<CrossNodeFanOutService> _logger;
    private readonly Func<PeerNodeConfiguration, CallInvoker>? _invokerFactory;
    private readonly Lock _metricsLock = new();
    private readonly Dictionary<string, PeerState> _peerStates = new(StringComparer.Ordinal);
    private long _eventsReceived;
    private long _eventsDuplicates;
    private long _resyncRequired;
    private long _streamErrors;
    private long _maxResumeLag;
    private string? _lastError;
    private DateTimeOffset? _lastErrorUtc;

    /// <summary>Creates the service for dependency injection.</summary>
    public CrossNodeFanOutService(
        DatabaseRegistry databaseRegistry,
        IOptions<ServerConfiguration> configuration,
        ILogger<CrossNodeFanOutService> logger)
        : this(databaseRegistry, configuration, logger, invokerFactory: null)
    {
    }

    /// <summary>Creates the service with an optional test transport invoker factory.</summary>
    public CrossNodeFanOutService(
        DatabaseRegistry databaseRegistry,
        IOptions<ServerConfiguration> configuration,
        ILogger<CrossNodeFanOutService> logger,
        Func<PeerNodeConfiguration, CallInvoker>? invokerFactory)
    {
        _databaseRegistry = databaseRegistry;
        _configuration = configuration.Value;
        _notifications = _configuration.Notifications;
        _crossNode = _notifications.CrossNode;
        _logger = logger;
        _invokerFactory = invokerFactory;
    }

    /// <summary>Gets whether the optional fan-out is enabled.</summary>
    public bool Enabled => _notifications.Enabled && _crossNode.Enabled;

    /// <summary>Gets a point-in-time cross-node fan-out metrics snapshot.</summary>
    public CrossNodeFanOutMetrics GetMetrics()
    {
        lock (_metricsLock)
        {
            return new CrossNodeFanOutMetrics
            {
                ConfiguredPeers = _crossNode.Peers.Count,
                ConnectedStreams = _peerStates.Values.Count(static state => state.Connected),
                EventsReceived = _eventsReceived,
                EventsDuplicates = _eventsDuplicates,
                MaxResumeLag = _maxResumeLag,
                ResyncRequired = _resyncRequired,
                StreamErrors = _streamErrors,
                LastError = _lastError,
                LastErrorUtc = _lastErrorUtc,
            };
        }
    }

    /// <summary>Gets peer/database stream status snapshots.</summary>
    public IReadOnlyList<CrossNodePeerStatus> GetPeerStatuses()
    {
        lock (_metricsLock)
        {
            return [.. _peerStates.Values.Select(static state => new CrossNodePeerStatus(
                state.Peer,
                state.Database,
                state.Connected,
                state.ResumeCommitSeq,
                state.EventsReceived,
                state.EventsDuplicates,
                state.StreamErrors))];
        }
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _crossNode.Validate();
        if (Enabled && string.IsNullOrWhiteSpace(_notifications.NodeId))
        {
            throw new InvalidOperationException("Notifications:NodeId is required when cross-node fan-out is enabled.");
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            return;
        }

        var tasks = new List<Task>();
        foreach (var peer in _crossNode.Peers)
        {
            if (string.Equals(peer.Name, _notifications.NodeId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var databaseName in _databaseRegistry.DatabaseNames.ToArray())
            {
                var key = PeerKey(peer.Name, databaseName);
                lock (_metricsLock)
                {
                    _peerStates[key] = new PeerState(peer.Name, databaseName);
                }

                tasks.Add(RunPeerDatabaseAsync(peer, databaseName, stoppingToken));
            }
        }

        if (tasks.Count == 0)
        {
            _logger.LogInformation("Cross-node notification fan-out is enabled but no remote peers are configured");
            return;
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    private async Task RunPeerDatabaseAsync(
        PeerNodeConfiguration peer,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var key = PeerKey(peer.Name, databaseName);
        var resumeSeq = 0L;
        var reconnectDelay = TimeSpan.FromMilliseconds(_crossNode.ReconnectDelayMilliseconds);

        while (!cancellationToken.IsCancellationRequested)
        {
            GrpcChannel? channel = null;
            try
            {
                CallInvoker invoker;
                if (_invokerFactory is not null)
                {
                    invoker = _invokerFactory(peer);
                }
                else
                {
                    channel = CreateChannel(peer);
                    invoker = channel.CreateCallInvoker();
                }

                var client = new FanOutGrpc.NotificationFanOutClient(invoker);
                using var call = client.StreamChanges(new PeerChangeStreamRequest
                {
                    NodeId = _notifications.NodeId,
                    ApiKey = _crossNode.PeerApiKey ?? string.Empty,
                    Database = databaseName,
                    ResumeCommitSeq = resumeSeq,
                }, cancellationToken: cancellationToken);

                SetConnected(key, true);
                _logger.LogInformation("Connected to peer '{Peer}' for database '{Database}'", LogText.OneLine(peer.Name), LogText.OneLine(databaseName));

                try
                {
                    while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
                    {
                        var notification = call.ResponseStream.Current;
                        if (notification.ResyncRequired || string.Equals(notification.Operation, "ResyncRequired", StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Increment(ref _resyncRequired);
                            resumeSeq = Math.Max(resumeSeq, notification.CommitSeq);
                            UpdateResume(key, resumeSeq);
                            continue;
                        }

                        if (string.Equals(notification.Operation, "Heartbeat", StringComparison.OrdinalIgnoreCase) ||
                            string.IsNullOrWhiteSpace(notification.Operation))
                        {
                            continue;
                        }

                        var database = _databaseRegistry.GetDatabase(databaseName);
                        if (database is null || !database.Changes.Enabled)
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(notification.OriginNode) ||
                            string.Equals(notification.OriginNode, _notifications.NodeId, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref _eventsDuplicates);
                            UpdateDuplicates(key);
                            continue;
                        }

                        var change = MapNotification(notification, databaseName);
                        if (database.Changes.PublishExternal(change, database.Notifications))
                        {
                            Interlocked.Increment(ref _eventsReceived);
                            UpdateReceived(key);
                        }
                        else
                        {
                            Interlocked.Increment(ref _eventsDuplicates);
                            UpdateDuplicates(key);
                        }

                        if (notification.CommitSeq > resumeSeq)
                        {
                            var lag = notification.CommitSeq - resumeSeq;
                            if (lag > Interlocked.Read(ref _maxResumeLag))
                            {
                                Interlocked.Exchange(ref _maxResumeLag, lag);
                            }

                            resumeSeq = notification.CommitSeq;
                            UpdateResume(key, resumeSeq);
                        }
                    }
                }
                finally
                {
                    SetConnected(key, false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _streamErrors);
                UpdateError(key, ex);
                _logger.LogWarning(
                    ex,
                    "Cross-node fan-out stream to peer '{Peer}' for database '{Database}' failed; retrying in {DelayMs} ms",
                    LogText.OneLine(peer.Name),
                    LogText.OneLine(databaseName),
                    _crossNode.ReconnectDelayMilliseconds);
            }
            finally
            {
                channel?.Dispose();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(reconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static GrpcChannel CreateChannel(PeerNodeConfiguration peer)
    {
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        };

        return GrpcChannel.ForAddress(peer.Endpoint, new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = 100 * 1024 * 1024,
            MaxSendMessageSize = 100 * 1024 * 1024,
            HttpVersion = System.Net.HttpVersion.Version20,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        });
    }

    private static ChangeEvent MapNotification(ChangeNotification notification, string databaseName)
    {
        var operation = Enum.TryParse<ChangeOperation>(notification.Operation, ignoreCase: true, out var parsed)
            ? parsed
            : ChangeOperation.Update;
        var timestamp = notification.TimestampUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(notification.TimestampUnixMs).UtcDateTime
            : DateTime.UtcNow;

        return new ChangeEvent
        {
            Database = databaseName,
            Table = notification.TableName,
            Operation = operation,
            CommitSeq = notification.CommitSeq,
            PrimaryKey = string.IsNullOrEmpty(notification.PrimaryKey) ? null : notification.PrimaryKey,
            OldValues = notification.OldValues.Count == 0
                ? null
                : notification.OldValues.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value, StringComparer.OrdinalIgnoreCase),
            NewValues = notification.NewValues.Count == 0
                ? null
                : notification.NewValues.ToDictionary(static pair => pair.Key, static pair => (object?)pair.Value, StringComparer.OrdinalIgnoreCase),
            TenantId = string.IsNullOrWhiteSpace(notification.TenantId) ? "default" : notification.TenantId,
            OriginNode = notification.OriginNode,
            TimestampUtc = timestamp,
        };
    }

    private static string PeerKey(string peer, string database) => $"{peer}|{database}";

    private void SetConnected(string key, bool connected)
    {
        lock (_metricsLock)
        {
            if (_peerStates.TryGetValue(key, out var state))
            {
                _peerStates[key] = state with { Connected = connected };
            }
        }
    }

    private void UpdateResume(string key, long resumeSeq)
    {
        lock (_metricsLock)
        {
            if (_peerStates.TryGetValue(key, out var state))
            {
                _peerStates[key] = state with { ResumeCommitSeq = resumeSeq };
            }
        }
    }

    private void UpdateReceived(string key)
    {
        lock (_metricsLock)
        {
            if (_peerStates.TryGetValue(key, out var state))
            {
                _peerStates[key] = state with { EventsReceived = state.EventsReceived + 1 };
            }
        }
    }

    private void UpdateDuplicates(string key)
    {
        lock (_metricsLock)
        {
            if (_peerStates.TryGetValue(key, out var state))
            {
                _peerStates[key] = state with { EventsDuplicates = state.EventsDuplicates + 1 };
            }
        }
    }

    private void UpdateError(string key, Exception exception)
    {
        lock (_metricsLock)
        {
            _lastError = exception.Message;
            _lastErrorUtc = DateTimeOffset.UtcNow;
            if (_peerStates.TryGetValue(key, out var state))
            {
                _peerStates[key] = state with { StreamErrors = state.StreamErrors + 1 };
            }
        }
    }

    private sealed record PeerState(
        string Peer,
        string Database,
        bool Connected = false,
        long ResumeCommitSeq = 0,
        long EventsReceived = 0,
        long EventsDuplicates = 0,
        long StreamErrors = 0);
}
