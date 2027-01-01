// <copyright file="ChangeFeed.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Notifications;

using System.Text.Json;
using System.Threading.Channels;
using SharpCoreDB.Interfaces;

/// <summary>The row operation carried by a change event.</summary>
public enum ChangeOperation
{
    /// <summary>A row was inserted.</summary>
    Insert,
    /// <summary>A row was updated.</summary>
    Update,
    /// <summary>A row was deleted.</summary>
    Delete,
    /// <summary>The table was truncated.</summary>
    Truncate,
    /// <summary>A DDL statement changed the table or database structure.</summary>
    Ddl,
}

/// <summary>Bit flags selecting which change operations a subscription receives.</summary>
[Flags]
public enum ChangeOperationKinds
{
    /// <summary>No operations.</summary>
    None = 0,
    /// <summary>Inserts.</summary>
    Insert = 1,
    /// <summary>Updates.</summary>
    Update = 2,
    /// <summary>Deletes.</summary>
    Delete = 4,
    /// <summary>Truncates.</summary>
    Truncate = 8,
    /// <summary>DDL.</summary>
    Ddl = 16,
    /// <summary>All operations.</summary>
    All = Insert | Update | Delete | Truncate | Ddl,
}

/// <summary>One committed table change delivered to subscribers.</summary>
public sealed record ChangeEvent
{
    /// <summary>Gets the database that committed the change.</summary>
    public required string Database { get; init; }
    /// <summary>Gets the changed table.</summary>
    public required string Table { get; init; }
    /// <summary>Gets the operation.</summary>
    public required ChangeOperation Operation { get; init; }
    /// <summary>Gets the commit sequence assigned once per committed transaction.</summary>
    public long CommitSeq { get; init; }
    /// <summary>Gets the primary key value, when known.</summary>
    public string? PrimaryKey { get; init; }
    /// <summary>Gets the old row image, when captured.</summary>
    public IReadOnlyDictionary<string, object?>? OldValues { get; init; }
    /// <summary>Gets the new row image, when captured.</summary>
    public IReadOnlyDictionary<string, object?>? NewValues { get; init; }
    /// <summary>Gets the columns touched by the statement, when known.</summary>
    public IReadOnlyList<string>? ChangedColumns { get; init; }
    /// <summary>Gets the tenant that produced the change.</summary>
    public string TenantId { get; init; } = "default";
    /// <summary>Gets the originating node id (cross-node fan-out identity).</summary>
    public string OriginNode { get; init; } = Environment.MachineName;
    /// <summary>Gets the UTC timestamp.</summary>
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Input used to create one subscription.</summary>
public sealed class ChangeSubscriptionDescriptor
{
    /// <summary>Gets the owning session id.</summary>
    public required string SessionId { get; init; }
    /// <summary>Gets the tenant id.</summary>
    public string TenantId { get; init; } = "default";
    /// <summary>Gets the table name, or empty for a query subscription.</summary>
    public string? TableName { get; init; }
    /// <summary>Gets the SELECT text for a query subscription.</summary>
    public string? Query { get; init; }
    /// <summary>Gets the operation filter.</summary>
    public ChangeOperationKinds Operations { get; init; } = ChangeOperationKinds.All;
    /// <summary>Gets the optional column filter.</summary>
    public IReadOnlyList<string>? Columns { get; init; }
    /// <summary>Gets the optional predicate filter.</summary>
    public string? Predicate { get; init; }
    /// <summary>Gets the last commit sequence the subscriber saw (0 = new).</summary>
    public long ResumeCommitSeq { get; init; }

    /// <summary>Includes events for every tenant and table (trusted peer fan-out subscriptions only).</summary>
    internal bool AllTenants { get; init; }

    /// <summary>Replays the retained window even when <see cref="ResumeCommitSeq"/> is zero (fresh peer stream).</summary>
    internal bool ReplayAllRetained { get; init; }
}

/// <summary>One subscriber with a bounded queue and its filter state.</summary>
public sealed class ChangeSubscription : IDisposable
{
    private readonly Channel<ChangeEvent> _queue;
    private readonly ChangeBackpressurePolicy _policy;
    private readonly Func<string, ITable?>? _tableResolver;
    private int _resyncRequired;
    private int _disconnected;
    private int _disposed;

    internal ChangeSubscription(
        string id,
        string sessionId,
        string tenantId,
        IReadOnlyCollection<string> tables,
        ChangeOperationKinds operations,
        IReadOnlyCollection<string>? columns,
        string? predicate,
        ChangeBackpressurePolicy policy,
        int capacity,
        Func<string, ITable?>? tableResolver,
        bool allTenants = false)
    {
        Id = id;
        SessionId = sessionId;
        TenantId = tenantId;
        Tables = tables;
        Operations = operations;
        Columns = columns;
        Predicate = predicate;
        AllTenants = allTenants;
        _policy = policy;
        _tableResolver = tableResolver;
        _queue = Channel.CreateBounded<ChangeEvent>(new BoundedChannelOptions(Math.Max(1, capacity))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Gets the unique subscription id.</summary>
    public string Id { get; }
    /// <summary>Gets the session that owns this subscription.</summary>
    public string SessionId { get; }
    /// <summary>Gets the tenant of this subscription.</summary>
    public string TenantId { get; }
    /// <summary>Gets whether the subscription includes every tenant (peer fan-out only).</summary>
    internal bool AllTenants { get; }
    /// <summary>Gets the dependent tables.</summary>
    public IReadOnlyCollection<string> Tables { get; }
    /// <summary>Gets the operation filter.</summary>
    public ChangeOperationKinds Operations { get; }
    /// <summary>Gets the optional column filter.</summary>
    public IReadOnlyCollection<string>? Columns { get; }
    /// <summary>Gets the optional predicate pre-filter.</summary>
    public string? Predicate { get; }
    /// <summary>Gets the reader of committed events for this subscriber.</summary>
    public ChannelReader<ChangeEvent> Reader => _queue.Reader;
    /// <summary>Gets whether the feed closed this subscription due to overflow or disconnect.</summary>
    public bool IsDisconnected => Volatile.Read(ref _disconnected) != 0;

    /// <summary>Consumes and returns whether a resync-required signal is pending.</summary>
    public bool ConsumeResyncRequired() => Interlocked.Exchange(ref _resyncRequired, 0) != 0;

    /// <summary>Marks a resync-required signal for this subscriber.</summary>
    public void MarkResyncRequired() => Interlocked.Exchange(ref _resyncRequired, 1);

    internal bool TryEnqueue(ChangeEvent change, out bool dropped)
    {
        dropped = false;
        if (IsDisconnected)
        {
            return false;
        }

        if (_queue.Writer.TryWrite(change))
        {
            return true;
        }

        dropped = true;
        if (_policy == ChangeBackpressurePolicy.Disconnect)
        {
            Volatile.Write(ref _disconnected, 1);
            _queue.Writer.TryComplete();
        }
        else
        {
            // DropAndResync and Block share the non-blocking overflow path: slow subscribers never stall writers.
            MarkResyncRequired();
        }

        return false;
    }

    internal bool Matches(ChangeEvent change)
    {
        if (!AllTenants && !string.Equals(TenantId, change.TenantId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!Tables.Contains("*") && !Tables.Contains(change.Table, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if ((Operations & KindOf(change.Operation)) == 0)
        {
            return false;
        }

        if (Columns is { Count: > 0 })
        {
            var changed = change.ChangedColumns;
            if (changed is { Count: > 0 })
            {
                if (!changed.Any(c => Columns.Contains(c, StringComparer.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
            else
            {
                var image = change.NewValues ?? change.OldValues;
                if (image is null || !Columns.Any(c => image.Keys.Contains(c, StringComparer.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        return string.IsNullOrWhiteSpace(Predicate) || MatchesPredicate(change);
    }

    private bool MatchesPredicate(ChangeEvent change)
    {
        var table = _tableResolver?.Invoke(change.Table);
        if (table is null)
        {
            return false;
        }

        return (change.NewValues is not null && Matches(table, change.NewValues)) ||
               (change.OldValues is not null && Matches(table, change.OldValues));
    }

    private bool Matches(ITable table, IReadOnlyDictionary<string, object?> row)
    {
        var mutable = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in row)
        {
            mutable[key] = value ?? DBNull.Value;
        }

        return table.MatchesPredicate(mutable, Predicate);
    }

    internal static ChangeOperationKinds KindOf(ChangeOperation operation) => operation switch
    {
        ChangeOperation.Insert => ChangeOperationKinds.Insert,
        ChangeOperation.Update => ChangeOperationKinds.Update,
        ChangeOperation.Delete => ChangeOperationKinds.Delete,
        ChangeOperation.Truncate => ChangeOperationKinds.Truncate,
        ChangeOperation.Ddl => ChangeOperationKinds.Ddl,
        _ => ChangeOperationKinds.None,
    };

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _disconnected, 1);
        _queue.Writer.TryComplete();
    }
}

/// <summary>Captured change before the feed assigns a commit sequence.</summary>
public sealed record CapturedChange
{
    /// <summary>Gets the table.</summary>
    public required string Table { get; init; }
    /// <summary>Gets the operation.</summary>
    public required ChangeOperation Operation { get; init; }
    /// <summary>Gets the primary key value.</summary>
    public string? PrimaryKey { get; init; }
    /// <summary>Gets the old row image.</summary>
    public IReadOnlyDictionary<string, object?>? OldValues { get; init; }
    /// <summary>Gets the new row image.</summary>
    public IReadOnlyDictionary<string, object?>? NewValues { get; init; }
    /// <summary>Gets changed columns.</summary>
    public IReadOnlyList<string>? ChangedColumns { get; init; }
}

/// <summary>Metrics snapshot for change notifications.</summary>
public sealed record ChangeFeedMetrics
{
    /// <summary>Gets the latest commit sequence.</summary>
    public long CommitSequence { get; init; }
    /// <summary>Gets active subscriptions.</summary>
    public int ActiveSubscriptions { get; init; }
    /// <summary>Gets retained events.</summary>
    public int RetainedEvents { get; init; }
    /// <summary>Gets total committed events published.</summary>
    public long Published { get; init; }
    /// <summary>Gets total deliveries queued.</summary>
    public long Delivered { get; init; }
    /// <summary>Gets total events dropped due to overflow/disconnect.</summary>
    public long Dropped { get; init; }
    /// <summary>Gets total resync-required signals raised.</summary>
    public long ResyncRequired { get; init; }
    /// <summary>Gets total external (cross-node) events accepted.</summary>
    public long ExternalReceived { get; init; }
    /// <summary>Gets total external (cross-node) events rejected as duplicates or loops.</summary>
    public long ExternalDuplicates { get; init; }
}

/// <summary>
/// Per-database change feed: commit-sequence retention, subscriber registry, bounded queues and optional PostgreSQL
/// auto-NOTIFY bridge. The feed is in-memory and per process; subscriptions and retention reset on restart.
/// </summary>
public sealed class ChangeFeed
{
    private readonly ChangeNotificationConfiguration _options;
    private readonly string _databaseName;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ChangeSubscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly List<ChangeEvent> _retention = [];
    private readonly HashSet<string> _externalSeen = new(StringComparer.Ordinal);
    private long _commitSeq;
    private long _published;
    private long _delivered;
    private long _dropped;
    private long _resync;
    private long _externalReceived;
    private long _externalDuplicates;
    private Func<string, ITable?>? _tableResolver;

    /// <summary>Creates a change feed for one hosted database.</summary>
    public ChangeFeed(string databaseName, ChangeNotificationConfiguration? options = null)
    {
        _databaseName = databaseName;
        _options = options ?? new ChangeNotificationConfiguration();
    }

    /// <summary>Gets whether notifications are enabled for this database.</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>Gets the configuration.</summary>
    public ChangeNotificationConfiguration Options => _options;

    /// <summary>Gets the latest committed commit sequence.</summary>
    public long CurrentCommitSequence
    {
        get { lock (_sync) { return _commitSeq; } }
    }

    /// <summary>Sets the table resolver used to evaluate predicate filters.</summary>
    public void SetTableResolver(Func<string, ITable?> resolver) => _tableResolver = resolver;

    /// <summary>Gets a point-in-time metrics snapshot.</summary>
    public ChangeFeedMetrics GetMetrics()
    {
        lock (_sync)
        {
            return new ChangeFeedMetrics
            {
                CommitSequence = _commitSeq,
                ActiveSubscriptions = _subscriptions.Count,
                RetainedEvents = _retention.Count,
                Published = _published,
                Delivered = _delivered,
                Dropped = _dropped,
                ResyncRequired = _resync,
                ExternalReceived = _externalReceived,
                ExternalDuplicates = _externalDuplicates,
            };
        }
    }

    /// <summary>Gets active subscription count.</summary>
    public int ActiveSubscriptionCount
    {
        get { lock (_sync) { return _subscriptions.Count; } }
    }

    /// <summary>
    /// Creates a subscription. When the requested resume token is within retention, missed matching events are queued
    /// before live events; when it is beyond retention, the subscription starts with ResyncRequired.
    /// </summary>
    public ChangeSubscription Subscribe(ChangeSubscriptionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var tables = ResolveTables(descriptor);
        var operations = descriptor.Operations == ChangeOperationKinds.None ? ChangeOperationKinds.All : descriptor.Operations;
        var predicate = string.IsNullOrWhiteSpace(descriptor.Predicate)
            ? (string.IsNullOrWhiteSpace(descriptor.Query) ? null : ChangeSqlInspector.ExtractWhere(descriptor.Query))
            : descriptor.Predicate;
        var columns = descriptor.Columns is { Count: > 0 } ? descriptor.Columns : null;
        var subscription = new ChangeSubscription(
            Guid.NewGuid().ToString("N"),
            descriptor.SessionId,
            descriptor.TenantId,
            tables,
            operations,
            columns,
            predicate,
            _options.BackpressurePolicy,
            _options.QueueCapacity,
            _tableResolver,
            descriptor.AllTenants);

        lock (_sync)
        {
            if (descriptor.ResumeCommitSeq > 0 || descriptor.ReplayAllRetained)
            {
                var oldest = _retention.Count > 0 ? _retention[0].CommitSeq : 0;
                var beyondWindow = descriptor.ResumeCommitSeq > _commitSeq ||
                    (descriptor.ResumeCommitSeq > 0 && descriptor.ResumeCommitSeq < _commitSeq &&
                     (oldest == 0 || descriptor.ResumeCommitSeq < oldest - 1));
                if (beyondWindow)
                {
                    subscription.MarkResyncRequired();
                    _resync++;
                }
                else
                {
                    foreach (var retained in _retention)
                    {
                        if (retained.CommitSeq > descriptor.ResumeCommitSeq && subscription.Matches(retained))
                        {
                            if (!subscription.TryEnqueue(retained, out var dropped))
                            {
                                if (dropped)
                                {
                                    _resync++;
                                }

                                break;
                            }
                        }
                    }
                }
            }

            _subscriptions[subscription.Id] = subscription;
        }

        return subscription;
    }

    private static IReadOnlyCollection<string> ResolveTables(ChangeSubscriptionDescriptor descriptor)
    {
        if (!string.IsNullOrWhiteSpace(descriptor.TableName))
        {
            return [descriptor.TableName.Trim()];
        }

        if (!string.IsNullOrWhiteSpace(descriptor.Query))
        {
            return ChangeSqlInspector.ExtractTables(descriptor.Query);
        }

        return [];
    }

    /// <summary>Removes and disposes a subscription by id (optionally requiring the owning session).</summary>
    public bool Unsubscribe(string subscriptionId, string? sessionId = null)
    {
        ChangeSubscription? subscription;
        lock (_sync)
        {
            if (_subscriptions.TryGetValue(subscriptionId, out subscription) &&
                sessionId is not null &&
                !string.Equals(subscription.SessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            _subscriptions.Remove(subscriptionId);
        }

        subscription?.Dispose();
        return subscription is not null;
    }

    /// <summary>Removes all subscriptions of a session (disconnect/stream end).</summary>
    public int RemoveSession(string sessionId)
    {
        List<ChangeSubscription> removed = [];
        lock (_sync)
        {
            foreach (var (id, subscription) in _subscriptions)
            {
                if (string.Equals(subscription.SessionId, sessionId, StringComparison.Ordinal))
                {
                    removed.Add(subscription);
                    _subscriptions.Remove(id);
                }
            }
        }

        foreach (var subscription in removed)
        {
            subscription.Dispose();
        }

        return removed.Count;
    }

    /// <summary>Removes and disposes every subscription (database unregister/shutdown).</summary>
    public int RemoveAllSubscriptions()
    {
        List<ChangeSubscription> removed;
        lock (_sync)
        {
            removed = _subscriptions.Values.ToList();
            _subscriptions.Clear();
        }

        foreach (var subscription in removed)
        {
            subscription.Dispose();
        }

        return removed.Count;
    }

    /// <summary>Removes subscriptions depending on a table (DROP/ALTER TABLE).</summary>
    public int RemoveTableSubscriptions(string tableName)
    {
        List<ChangeSubscription> removed = [];
        lock (_sync)
        {
            foreach (var (id, subscription) in _subscriptions)
            {
                if (subscription.Tables.Contains(tableName, StringComparer.OrdinalIgnoreCase))
                {
                    removed.Add(subscription);
                    _subscriptions.Remove(id);
                }
            }
        }

        foreach (var subscription in removed)
        {
            subscription.Dispose();
        }

        return removed.Count;
    }

    /// <summary>
    /// Publishes one committed transaction's changes. Assigns one commit sequence for the transaction, appends events
    /// in statement order to retention, delivers non-blocking to matching subscribers and optionally emits PG auto-NOTIFY.
    /// </summary>
    internal IReadOnlyList<ChangeEvent> PublishCommitted(
        string tenantId,
        IReadOnlyList<CapturedChange> changes,
        NotificationBus? pgBus = null,
        string? originNode = null)
    {
        if (!_options.Enabled || changes.Count == 0)
        {
            return [];
        }

        List<ChangeSubscription>? disconnect = null;
        List<ChangeEvent> published;
        lock (_sync)
        {
            var sequence = ++_commitSeq;
            var timestamp = DateTime.UtcNow;
            published = new List<ChangeEvent>(changes.Count);
            foreach (var captured in changes)
            {
                var change = new ChangeEvent
                {
                    Database = _databaseName,
                    Table = captured.Table,
                    Operation = captured.Operation,
                    CommitSeq = sequence,
                    PrimaryKey = captured.PrimaryKey,
                    OldValues = captured.OldValues,
                    NewValues = captured.NewValues,
                    ChangedColumns = captured.ChangedColumns,
                    TenantId = tenantId,
                    OriginNode = originNode ?? _options.NodeId,
                    TimestampUtc = timestamp,
                };
                published.Add(change);
                if (_options.RetentionSize > 0)
                {
                    _retention.Add(change);
                    if (_retention.Count > _options.RetentionSize)
                    {
                        _retention.RemoveRange(0, _retention.Count - _options.RetentionSize);
                    }
                }

                _published++;
            }

            foreach (var subscription in _subscriptions.Values)
            {
                foreach (var change in published)
                {
                    if (!subscription.Matches(change))
                    {
                        continue;
                    }

                    if (subscription.TryEnqueue(change, out var dropped))
                    {
                        _delivered++;
                    }
                    else if (dropped)
                    {
                        _dropped++;
                        if (subscription.IsDisconnected)
                        {
                            (disconnect ??= []).Add(subscription);
                        }
                        else
                        {
                            _resync++;
                        }
                    }
                }
            }

            if (disconnect is not null)
            {
                foreach (var subscription in disconnect)
                {
                    _subscriptions.Remove(subscription.Id);
                }
            }
        }

        if (disconnect is not null)
        {
            foreach (var subscription in disconnect)
            {
                subscription.Dispose();
            }
        }

        foreach (var change in published)
        {
            if (change.Operation == ChangeOperation.Ddl)
            {
                RemoveTableSubscriptions(change.Table);
            }
        }

        if (pgBus is not null && _options.PgAutoNotify)
        {
            foreach (var change in published)
            {
                var channel = "scdb_changes_" + change.Table.ToLowerInvariant();
                var payload = JsonSerializer.Serialize(new
                {
                    commit_seq = change.CommitSeq,
                    database = change.Database,
                    table = change.Table,
                    operation = change.Operation.ToString(),
                    primary_key = change.PrimaryKey,
                    origin_node = change.OriginNode,
                });
                pgBus.Publish(0, channel, payload);
            }
        }

        return published;
    }

    /// <summary>
    /// Delivers an external (cross-node) event after verifying origin+sequence de-duplication. Returns false when it is
    /// a duplicate or origin is this node.
    /// </summary>
    internal bool PublishExternal(ChangeEvent change, NotificationBus? pgBus = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!_options.Enabled || string.Equals(change.OriginNode, _options.NodeId, StringComparison.Ordinal))
        {
            lock (_sync)
            {
                _externalDuplicates++;
            }

            return false;
        }

        var key = $"{change.OriginNode}|{change.CommitSeq}|{change.PrimaryKey}|{change.Operation}";
        lock (_sync)
        {
            if (!_externalSeen.Add(key))
            {
                _externalDuplicates++;
                return false;
            }

            if (_externalSeen.Count > 4096)
            {
                _externalSeen.Clear();
                _externalSeen.Add(key);
            }

            _externalReceived++;
        }

        return PublishCommitted(change.TenantId, [new CapturedChange
        {
            Table = change.Table,
            Operation = change.Operation,
            PrimaryKey = change.PrimaryKey,
            OldValues = change.OldValues,
            NewValues = change.NewValues,
            ChangedColumns = change.ChangedColumns,
        }], pgBus, originNode: change.OriginNode).Count > 0;
    }
}
