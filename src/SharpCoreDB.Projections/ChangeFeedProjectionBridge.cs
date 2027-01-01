// <copyright file="ChangeFeedProjectionBridge.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Projections;

using SharpCoreDB.EventSourcing;

/// <summary>
/// Bridges event-store entries produced by the change-feed adapter to projections, including catch-up from a
/// server commit sequence and full rebuilds. Projection progress is tracked with the regular projection
/// checkpoint store while the change-feed adapter tracks the server resume token separately.
/// </summary>
public sealed class ChangeFeedProjectionBridge(
    IEventStore eventStore,
    IProjectionCheckpointStore checkpointStore,
    TimeProvider? timeProvider = null)
{
    private readonly IEventStore _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
    private readonly IProjectionCheckpointStore _checkpointStore = checkpointStore ?? throw new ArgumentNullException(nameof(checkpointStore));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Catches a projection up over stored change events, optionally ignoring events whose mapped server commit
    /// sequence is lower than <paramref name="fromCommitSequence"/>. Existing projection checkpoints are honoured.
    /// </summary>
    public Task<ProjectionRunResult> CatchUpAsync(
        IProjection projection,
        ProjectionRunRequest request,
        long? fromCommitSequence = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projection);
        if (request.BatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "BatchSize must be greater than zero.");
        }

        return fromCommitSequence is > 0
            ? RunFilteredAsync(projection, request, fromCommitSequence.Value, resetCheckpoint: false, cancellationToken)
            : new InlineProjectionRunner(_checkpointStore).RunAsync(_eventStore, projection, request, cancellationToken);
    }

    /// <summary>
    /// Rebuilds a projection from stored change events. The projection checkpoint is reset first; when
    /// <paramref name="fromCommitSequence"/> is greater than zero only events mapped at or after that server commit
    /// sequence are replayed.
    /// </summary>
    public async Task<ProjectionRunResult> RebuildAsync(
        IProjection projection,
        string databaseId,
        string tenantId,
        int batchSize,
        long fromCommitSequence = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "BatchSize must be greater than zero.");
        }

        await _checkpointStore.SaveCheckpointAsync(
            new ProjectionCheckpoint(projection.Name, databaseId, tenantId, 0, _timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);

        var request = new ProjectionRunRequest(databaseId, tenantId, 1, batchSize);
        return fromCommitSequence > 0
            ? await RunFilteredAsync(projection, request, fromCommitSequence, resetCheckpoint: true, cancellationToken).ConfigureAwait(false)
            : await new InlineProjectionRunner(_checkpointStore).RunAsync(_eventStore, projection, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProjectionRunResult> RunFilteredAsync(
        IProjection projection,
        ProjectionRunRequest request,
        long fromCommitSequence,
        bool resetCheckpoint,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var checkpoint = resetCheckpoint
            ? null
            : await _checkpointStore.GetCheckpointAsync(projection.Name, request.DatabaseId, request.TenantId, cancellationToken).ConfigureAwait(false);
        var nextGlobal = checkpoint is { } existing ? existing.GlobalSequence + 1 : 1;

        // Locate the first stored event at or after the requested server commit sequence. Events before it are
        // scanned once but never passed to the projection.
        long? firstGlobal = null;
        var scanFrom = 1L;
        while (firstGlobal is null)
        {
            var scan = await _eventStore.ReadAllAsync(scanFrom, request.BatchSize, cancellationToken).ConfigureAwait(false);
            if (scan.Events.Count == 0)
            {
                break;
            }

            foreach (var envelope in scan.Events)
            {
                var commitSeq = ChangeFeedEventMapper.ReadCommitSequence(envelope);
                if (commitSeq is { } seq && seq >= fromCommitSequence)
                {
                    firstGlobal = envelope.GlobalSequence;
                    break;
                }
            }

            if (firstGlobal is not null)
            {
                break;
            }

            var last = scan.Events[^1].GlobalSequence;
            if (last < scanFrom)
            {
                break;
            }

            scanFrom = last + 1;
        }

        if (firstGlobal is null)
        {
            return new ProjectionRunResult(0, checkpoint?.GlobalSequence ?? 0);
        }

        var start = Math.Max(nextGlobal, firstGlobal.Value);
        var processed = 0;
        var lastGlobal = checkpoint?.GlobalSequence ?? start - 1;
        var context = new ProjectionExecutionContext(request.DatabaseId, request.TenantId);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await _eventStore.ReadAllAsync(start, request.BatchSize, cancellationToken).ConfigureAwait(false);
            if (read.Events.Count == 0)
            {
                break;
            }

            foreach (var envelope in read.Events)
            {
                var commitSeq = ChangeFeedEventMapper.ReadCommitSequence(envelope);
                if (commitSeq is { } seq && seq >= fromCommitSequence)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await projection.ProjectAsync(envelope, context, cancellationToken).ConfigureAwait(false);
                    processed++;
                }

                lastGlobal = envelope.GlobalSequence;
            }

            await _checkpointStore.SaveCheckpointAsync(
                new ProjectionCheckpoint(projection.Name, request.DatabaseId, request.TenantId, lastGlobal, _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);

            var last = read.Events[^1].GlobalSequence;
            if (last < start)
            {
                break;
            }

            start = last + 1;
        }

        return new ProjectionRunResult(processed, lastGlobal);
    }
}
