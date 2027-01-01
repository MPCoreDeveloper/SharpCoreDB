# Feature Specification: Event Sourcing / CQRS change-feed bridge

**Feature Branch**: `025-es-cqrs-bridge`

**Created**: 2027-01-01

**Status**: Implemented

**Input**: Epic #1250 and child issues #1251-#1254.

## User Scenarios & Testing

### User Story 1 - Change records become ordered event-store entries (Priority: P1)

A change-feed subscriber adapter consumes `SharpCoreDB.Client` subscriptions, maps each `ChangeRecord` to
a typed event with schema version and commit metadata, and appends committed transactions in order to
either an in-memory or persistent event store.

**Independent Test**: A fake source yields a transaction's records; all are appended with mapped event
types and metadata, and the checkpoint holds the commit sequence.

### User Story 2 - Resume, dedupe and ResyncRequired (Priority: P1)

The adapter resumes from its persisted checkpoint, skips replayed commit sequences, and signals
`ResyncRequired` when the server retention window no longer covers the token.

**Independent Test**: Pre-saved checkpoint 5 yields a replay of seq 5 (skipped) and seq 6 (appended).
A ResyncRequired record raises the callback and continues with live events.

### User Story 3 - Projection catch-up and rebuild (Priority: P2)

Projections can catch up from a server commit sequence using stored change events and can rebuild from a
given commit sequence while resetting the projection checkpoint.

**Independent Test**: Events at commit sequences 1,2,3 project only 2,3 for catch-up; rebuild resets the
checkpoint and replays from commit sequence 2.

### User Story 4 - Persistent demo and docs (Priority: P3)

A persistent-storage demo and guide show the adapter, checkpoints, event store and projection rebuild.

**Independent Test**: Demo project compiles and documents the persistent flow; docs describe guarantees and limits.

## Requirements

- **FR-001**: Mapper maps operation to stable event type, stream id `changes:<db>:<table>`, payload and metadata with schema version 1 and commit sequence.
- **FR-002**: Adapter lives in the optional EventSourcing package, uses the client SDK change subscription source, and supports in-memory and persistent stores/checkpoints.
- **FR-003**: Batch by commit sequence; append and checkpoint a transaction before advancing resume; skip records at/below last flushed sequence; never reorder.
- **FR-004**: ResyncRequired raises callback/metric and continues live events; projection bridge supports catch-up from commit sequence and full rebuild with checkpoint reset.
- **FR-005**: Persistent checkpoint store reopens across database reopen; persistent demo uses persistent event and checkpoint stores.
- **FR-006**: Tests cover mapping, batch append, resume/dedupe, ResyncRequired, persistent checkpoint, catch-up and rebuild.

## Acceptance and state checklist

Invariants
- [x] I1: No rolled-back work reaches the event store (server feed guarantees; adapter only sees committed changes).
- [x] I2: A committed transaction batch is not observed twice after a persisted checkpoint resume; event order within a transaction is preserved.

Reference rows
| # | Statement/state | Reference result | Test name |
|---|---|---|---|
| 1 | Map Insert with PK and images | row inserted event, stream id, payload/metadata commit seq | `EventMapper_MapsOperationAndMetadataAndStreamId` |
| 2 | Transaction commit seq 1 with two rows + seq 2 update | all three events appended, checkpoint 2 | `SubscriberAdapter_AppendsCommittedTransactionBatchAndPersistsCheckpoint` |
| 3 | Resume from checkpoint 5, replay plan includes 5 and 6 | seq 5 skipped, seq 6 appended | `SubscriberAdapter_ResumeFromCheckpointSkipsReplayedSequences` |
| 4 | ResyncRequired seq 10 then live seq 11 | callback fires, resync metric set, live event appended | `SubscriberAdapter_ResyncRequired_SignalsCallbackAndKeepsLiveEvents` |
| 5 | Persistent checkpoint reopened | commit seq 42 persists | `PersistentCheckpointStore_AfterReopen_LoadsPersistedCheckpoint` |
| 6 | Catch up from commit seq 2 over stored 1,2,3 | only 2 and 3 projected | `CatchUpFromCommitSequence_ProcessesOnlyMatchingEventsInOrder` |
| 7 | Rebuild from commit seq 2 with existing checkpoint | checkpoint reset/replayed, only seq 2 | `RebuildFromCommitSequence_ResetsCheckpointAndReplaysFromRequestedSequence` |

State checklist: event store append/checkpoint ordering, projection checkpoint store, adapter metrics and
resync flag; restart reloads checkpoint from persistent store and resumes with `CommitSeq`; persistence in
SharpCoreDB tables uses explicit flush/force-save.
