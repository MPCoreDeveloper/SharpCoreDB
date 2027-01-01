// <copyright file="NotificationFanOutService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Notifications;

using global::Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Protocol;
using FanOutGrpc = SharpCoreDB.Server.Protocol.NotificationFanOut;

/// <summary>
/// TLS-only peer stream that exposes one database's locally committed change events to another server node.
/// Remote nodes authenticate with the shared peer API key; events received from another node are never
/// re-broadcast, so the fan-out topology cannot form loops.
/// </summary>
public sealed class NotificationFanOutService(
    DatabaseRegistry databaseRegistry,
    IOptions<ServerConfiguration> configuration,
    ILogger<NotificationFanOutService> logger) : FanOutGrpc.NotificationFanOutBase
{
    private readonly DatabaseRegistry _databaseRegistry = databaseRegistry;
    private readonly CrossNodeFanOutConfiguration _crossNode = configuration.Value.Notifications.CrossNode;
    private readonly ChangeNotificationConfiguration _notifications = configuration.Value.Notifications;
    private readonly ILogger<NotificationFanOutService> _logger = logger;

    /// <inheritdoc />
    public override async Task StreamChanges(
        PeerChangeStreamRequest request,
        IServerStreamWriter<ChangeNotification> responseStream,
        ServerCallContext context)
    {
        if (!_notifications.Enabled || !_crossNode.Enabled)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Cross-node change fan-out is disabled."));
        }

        if (!IsAuthorizedPeer(request.ApiKey))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Invalid peer credentials."));
        }

        if (string.IsNullOrWhiteSpace(request.Database))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A database name is required."));
        }

        if (string.IsNullOrWhiteSpace(request.NodeId) || string.Equals(request.NodeId, _notifications.NodeId, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A distinct peer node id is required."));
        }

        var database = _databaseRegistry.GetDatabase(request.Database)
            ?? throw new RpcException(new Status(StatusCode.NotFound, $"Database '{request.Database}' is not hosted on this node."));
        var feed = database.Changes;
        if (!feed.Enabled)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Change notifications are disabled on this node."));
        }

        _logger.LogInformation(
            "Peer '{PeerNode}' opened change fan-out stream for database '{Database}' at resume sequence {ResumeSeq}",
            LogText.OneLine(request.NodeId),
            LogText.OneLine(request.Database),
            request.ResumeCommitSeq);

        using var subscription = feed.Subscribe(new ChangeSubscriptionDescriptor
        {
            SessionId = "peer:" + request.NodeId,
            TenantId = "*",
            TableName = "*",
            Operations = ChangeOperationKinds.All,
            ResumeCommitSeq = request.ResumeCommitSeq,
            AllTenants = true,
            ReplayAllRetained = request.ResumeCommitSeq <= 0,
        });

        var heartbeat = TimeSpan.FromSeconds(Math.Max(1, feed.Options.HeartbeatSeconds));
        var cancellationToken = context.CancellationToken;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (subscription.ConsumeResyncRequired())
                {
                    await responseStream.WriteAsync(new ChangeNotification
                    {
                        CommitSeq = feed.CurrentCommitSequence,
                        Database = database.Configuration.Name,
                        Operation = "ResyncRequired",
                        ResyncRequired = true,
                        OriginNode = feed.Options.NodeId,
                        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    }, cancellationToken).ConfigureAwait(false);
                }

                var hasData = false;
                using (var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    heartbeatCts.CancelAfter(heartbeat);
                    try
                    {
                        hasData = await subscription.Reader.WaitToReadAsync(heartbeatCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        await responseStream.WriteAsync(new ChangeNotification
                        {
                            Database = database.Configuration.Name,
                            Operation = "Heartbeat",
                            OriginNode = feed.Options.NodeId,
                            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!hasData)
                {
                    break;
                }

                while (subscription.Reader.TryRead(out var change))
                {
                    // External events are applied by the receiving node for local subscribers only; forwarding them
                    // again would create a loop in a ring or full-mesh topology.
                    if (!string.Equals(change.OriginNode, feed.Options.NodeId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    await responseStream.WriteAsync(ToProto(change, request.NodeId), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Peer disconnected.
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Peer '{PeerNode}' change stream closed", LogText.OneLine(request.NodeId));
        }
        finally
        {
            feed.RemoveSession("peer:" + request.NodeId);
        }
    }

    private bool IsAuthorizedPeer(string? apiKey)
    {
        var expected = _crossNode.PeerApiKey;
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrEmpty(apiKey))
        {
            return false;
        }

        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(expected);
        var receivedBytes = System.Text.Encoding.UTF8.GetBytes(apiKey);
        return expectedBytes.Length == receivedBytes.Length &&
               System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedBytes, receivedBytes);
    }

    private static ChangeNotification ToProto(ChangeEvent change, string peerNode)
    {
        var notification = new ChangeNotification
        {
            CommitSeq = change.CommitSeq,
            Database = change.Database,
            TableName = change.Table,
            Operation = change.Operation.ToString(),
            PrimaryKey = change.PrimaryKey ?? string.Empty,
            SubscriptionId = peerNode,
            TenantId = change.TenantId,
            OriginNode = change.OriginNode,
            TimestampUnixMs = new DateTimeOffset(DateTime.SpecifyKind(change.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        };

        AddValues(notification.OldValues, change.OldValues);
        AddValues(notification.NewValues, change.NewValues);
        return notification;
    }

    private static void AddValues(
        IDictionary<string, string> target,
        IReadOnlyDictionary<string, object?>? source)
    {
        if (source is null)
        {
            return;
        }

        foreach (var (key, value) in source)
        {
            target[key] = value is null or DBNull
                ? string.Empty
                : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
