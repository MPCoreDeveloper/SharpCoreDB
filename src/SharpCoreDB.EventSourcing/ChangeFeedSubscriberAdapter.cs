// <copyright file="ChangeFeedSubscriberAdapter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EventSourcing;

using SharpCoreDB.Client;

/// <summary>Options for a change-feed subscriber adapter.</summary>
public sealed class ChangeFeedSubscriberOptions
{
    /// <summary>Gets the stable checkpoint scope (for example <c>orders-projection</c>).</summary>
    public required string Scope { get; init; }

    /// <summary>Gets the table to subscribe to; mutually exclusive with <see cref="Query"/>.</summary>
    public string? TableName { get; init; }

    /// <summary>Gets the SELECT query to subscribe to; mutually exclusive with <see cref="TableName"/>.</summary>
    public string? Query { get; init; }

    /// <summary>Gets the operation filter.</summary>
    public ChangeKinds Kinds { get; init; } = ChangeKinds.All;

    /// <summary>Gets the optional predicate pre-filter.</summary>
    public string? Predicate { get; init; }

    /// <summary>Gets the optional column filter.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Gets the initial commit sequence used when no checkpoint exists yet.</summary>
    public long FromCommitSeq { get; init; }
}

/// <summary>Metrics snapshot for <see cref="ChangeFeedSubscriberAdapter"/>.</summary>
public sealed record ChangeFeedSubscriberMetrics
{
    /// <summary>Gets the last commit sequence appended and checkpointed.</summary>
    public long LastCommitSeq { get; init; }
    /// <summary>Gets total change events appended to the event store.</summary>
    public long EventsAppended { get; init; }
    /// <summary>Gets total duplicate or out-of-order events skipped.</summary>
    public long DuplicatesSkipped { get; init; }
    /// <summary>Gets total ResyncRequired signals received from the server.</summary>
    public long ResyncRequired { get; init; }
    /// <summary>Gets whether a resync is currently required for this adapter.</summary>
    public bool IsResyncRequired { get; init; }
}

/// <summary>
/// Event Sourcing / CQRS bridge: subscribes through the SharpCoreDB.Client change-feed API and appends committed
/// changes as ordered event-store entries, batching one transaction (commit sequence) at a time and persisting the
/// resume token in a checkpoint store. Supports in-memory and persistent event stores and checkpoints.
/// </summary>
public sealed class ChangeFeedSubscriberAdapter
{
    private readonly ISharpCoreDbChangeFeedSource _source;
    private readonly IEventStore _eventStore;
    private readonly ChangeFeedSubscriberOptions _options;
    private readonly IChangeFeedCheckpointStore _checkpointStore;
    private readonly TimeProvider _timeProvider;
    private long _lastCommitSeq;
    private long _eventsAppended;
    private long _duplicatesSkipped;
    private long _resyncRequired;
    private int _isResyncRequired;

    /// <summary>Creates an adapter over a SharpCoreDB client connection.</summary>
    public ChangeFeedSubscriberAdapter(
        SharpCoreDBConnection connection,
        IEventStore eventStore,
        ChangeFeedSubscriberOptions options,
        IChangeFeedCheckpointStore? checkpointStore = null,
        TimeProvider? timeProvider = null)
        : this((ISharpCoreDbChangeFeedSource)connection, eventStore, options, checkpointStore, timeProvider)
    {
    }

    /// <summary>Creates an adapter over a custom change-feed source (used by tests and custom transports).</summary>
    public ChangeFeedSubscriberAdapter(
        ISharpCoreDbChangeFeedSource source,
        IEventStore eventStore,
        ChangeFeedSubscriberOptions options,
        IChangeFeedCheckpointStore? checkpointStore = null,
        TimeProvider? timeProvider = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Scope);
        if (string.IsNullOrWhiteSpace(options.TableName) == string.IsNullOrWhiteSpace(options.Query))
        {
            throw new ArgumentException("Exactly one of TableName or Query must be set.", nameof(options));
        }

        _checkpointStore = checkpointStore ?? new InMemoryChangeFeedCheckpointStore();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised when the server says the resume token is outside its retention window.</summary>
    public event Action<long>? ResyncRequired;

    /// <summary>Gets the last commit sequence appended and checkpointed.</summary>
    public long LastCommitSeq => Interlocked.Read(ref _lastCommitSeq);

    /// <summary>Gets a metric snapshot.</summary>
    public ChangeFeedSubscriberMetrics GetMetrics() => new()
    {
        LastCommitSeq = Interlocked.Read(ref _lastCommitSeq),
        EventsAppended = Interlocked.Read(ref _eventsAppended),
        DuplicatesSkipped = Interlocked.Read(ref _duplicatesSkipped),
        ResyncRequired = Interlocked.Read(ref _resyncRequired),
        IsResyncRequired = Volatile.Read(ref _isResyncRequired) != 0,
    };

    /// <summary>
    /// Runs the subscription until cancellation, appending each commit sequence's events as a batch and saving
    /// the checkpoint after a successful batch append. On cancellation the current batch is flushed.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var checkpoint = await _checkpointStore.GetAsync(_options.Scope, cancellationToken).ConfigureAwait(false);
        var resumeSeq = checkpoint?.LastCommitSeq ?? _options.FromCommitSeq;
        var lastFlushedSeq = resumeSeq;
        Interlocked.Exchange(ref _lastCommitSeq, resumeSeq);

        var pending = new List<ChangeRecord>();
        var pendingSeq = 0L;

        async Task FlushPendingAsync(CancellationToken token)
        {
            if (pending.Count == 0)
            {
                return;
            }

            foreach (var group in pending.GroupBy(static change =>
                         ChangeFeedEventMapper.GetStreamId(change.Database, change.Table)))
            {
                var entries = group.Select(change => ChangeFeedEventMapper.Map(change, _timeProvider)).ToList();
                await _eventStore.AppendEventsAsync(group.Key, entries, token).ConfigureAwait(false);
            }

            var flushedSeq = pendingSeq;
            pending.Clear();
            lastFlushedSeq = Math.Max(lastFlushedSeq, flushedSeq);
            await _checkpointStore.SaveAsync(
                new ChangeFeedCheckpoint(_options.Scope, flushedSeq, _timeProvider.GetUtcNow()),
                token).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastCommitSeq, flushedSeq);
        }

        try
        {
            var stream = _options.Query is { Length: > 0 }
                ? _source.SubscribeQueryAsync(_options.Query, _options.Kinds, _options.Predicate, resumeSeq, cancellationToken)
                : _source.SubscribeAsync(_options.TableName!, _options.Kinds, _options.Predicate, _options.Columns, resumeSeq, cancellationToken);

            await foreach (var record in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(record.Operation, "Heartbeat", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (record.ResyncRequired || string.Equals(record.Operation, "ResyncRequired", StringComparison.OrdinalIgnoreCase))
                {
                    await FlushPendingAsync(cancellationToken).ConfigureAwait(false);
                    pendingSeq = 0;
                    Interlocked.Increment(ref _resyncRequired);
                    Volatile.Write(ref _isResyncRequired, 1);
                    ResyncRequired?.Invoke(record.CommitSeq);
                    continue;
                }

                if (record.CommitSeq <= lastFlushedSeq)
                {
                    Interlocked.Increment(ref _duplicatesSkipped);
                    continue;
                }

                if (pending.Count > 0 && record.CommitSeq != pendingSeq)
                {
                    await FlushPendingAsync(cancellationToken).ConfigureAwait(false);
                }

                pendingSeq = record.CommitSeq;
                pending.Add(record);
                Interlocked.Increment(ref _eventsAppended);
            }
        }
        finally
        {
            if (pending.Count > 0)
            {
                await FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
