# Event Sourcing / CQRS change-feed bridge (feature 025, epic #1250)

The optional `SharpCoreDB.EventSourcing` package consumes `SharpCoreDB.Server` change notifications
through the `SharpCoreDB.Client` SDK and turns them into ordered event-store entries. Projections can
catch up and rebuild from the stored changes. Core `SharpCoreDB` keeps zero new dependencies; the
EventSourcing package remains optional.

## Design and event mapping (#1251)

- `ChangeFeedEventMapper` maps a `ChangeRecord` to an `EventAppendEntry`:
  - stream id: `changes:<database>:<table>` (non-alphanumeric characters normalised to `_`);
  - event type: `Insert → TableRowInserted`, `Update → TableRowUpdated`, `Delete → TableRowDeleted`,
    `Truncate → TableTruncated`, `Ddl → SchemaChanged`, other → `TableChanged`;
  - payload (`ChangeFeedEventPayload`, schema version 1): database, table, operation, primary key,
    old/new value maps, commit sequence, subscription id and resync flag;
  - metadata (`ChangeFeedEventMetadata`, schema version 1): schema version, commit sequence, operation,
    subscription id and resync flag. `ReadMetadata`/`ReadCommitSequence` decode it for projections.
- **Idempotency and ordering** — the adapter batches events by server commit sequence. A transaction's
  events are appended grouped per stream and the checkpoint (`LastCommitSeq`) is saved only after the
  whole batch is appended. On resume the server replays sequences strictly after the checkpoint
  (`ResumeCommitSeq`); records at or below the last flushed sequence are skipped as duplicates.
  Events are appended in commit-sequence order and preserve server statement order inside a transaction.
- **Rollback** — the server never emits committed changes for rolled-back transactions, so the event
  store cannot observe them.

## Subscriber adapter (#1252)

`ChangeFeedSubscriberAdapter` lives in `SharpCoreDB.EventSourcing` and takes either a
`SharpCoreDBConnection` (via the `ISharpCoreDbChangeFeedSource` interface implemented by the client SDK)
or a custom `ISharpCoreDbChangeFeedSource` implementation.

- Works with both in-memory (`InMemoryEventStore` + `InMemoryChangeFeedCheckpointStore`) and persistent
  (`SharpCoreDbEventStore` + `SharpCoreDbChangeFeedCheckpointStore`) stores.
- `ChangeFeedSubscriberOptions` selects a table or `SELECT` query, operation kinds, predicate/columns,
  checkpoint `Scope` and optional initial `FromCommitSeq`.
- `ChangeFeedSubscriberMetrics` reports `LastCommitSeq`, events appended, duplicates skipped,
  `ResyncRequired` count and whether a resync is pending.
- `ResyncRequired` is raised as a callback event (`ResyncRequired(long commitSeq)`); the current live
  stream continues so subscribers can keep receiving after signalling the gap.
- On cancellation the in-flight commit-sequence batch is flushed with a final checkpoint so a graceful
  stop does not lose already received events.

## Projection catch-up and rebuild (#1253)

`ChangeFeedProjectionBridge` (in `SharpCoreDB.Projections`) connects the event store to `IProjection`s:

- `CatchUpAsync(projection, request, fromCommitSequence)` honours existing projection checkpoints, scans
  the global event stream and projects only envelopes whose mapped server commit sequence is at or after
  `fromCommitSequence` (or uses `InlineProjectionRunner` for an unfiltered catch-up).
- `RebuildAsync(projection, databaseId, tenantId, batchSize, fromCommitSequence)` resets the projection
  checkpoint to 0 and replays matching envelopes in global order, saving checkpoints per batch.
- On `ResyncRequired`, the consumer should call `RebuildAsync` (or reset the projection read model) because
  the server retention window no longer contains the missed commit sequences. The adapter checkpoint's
  next live sequence will continue advancing once the stream resumes.

## Persistent demo and docs (#1254)

`Examples/EventSourcing/OrderManagement.ChangeFeedDemo` runs the persistent flow end to end:
`SharpCoreDbEventStore` + `SharpCoreDbChangeFeedCheckpointStore` + `SharpCoreDbProjectionCheckpointStore`,
catch-up and rebuild from commit sequence 2. See its `README.md` for replacing the sample source with a
live `SharpCoreDBConnection`.

## Tests

- `tests/SharpCoreDB.EventSourcing.Tests/ChangeFeedBridgeTests.cs`:
  `EventMapper_MapsOperationAndMetadataAndStreamId`,
  `SubscriberAdapter_AppendsCommittedTransactionBatchAndPersistsCheckpoint`,
  `SubscriberAdapter_ResumeFromCheckpointSkipsReplayedSequences`,
  `SubscriberAdapter_ResyncRequired_SignalsCallbackAndKeepsLiveEvents`,
  `PersistentCheckpointStore_AfterReopen_LoadsPersistedCheckpoint`.
- `tests/SharpCoreDB.Projections.Tests/ChangeFeedProjectionBridgeTests.cs`:
  `CatchUpFromCommitSequence_ProcessesOnlyMatchingEventsInOrder`,
  `RebuildFromCommitSequence_ResetsCheckpointAndReplaysFromRequestedSequence`.

## Guarantees and limits

- No event from a rolled-back transaction reaches the event store.
- A complete commit-sequence batch is skipped on resume after its checkpoint was saved, so projections do
  not observe it twice; events inside a transaction are never reordered by the adapter.
- Append and checkpoint are separate stores/operations; a process crash between appending a batch and
  saving its checkpoint can replay that batch (at-least-once delivery). Consumers that require exact
  once-only read-model effects should make projection handlers idempotent keyed by
  `(database, table, commitSeq, primaryKey, operation)` metadata.
- Change-feed retention is per server process and in-memory; retention loss emits `ResyncRequired`.
