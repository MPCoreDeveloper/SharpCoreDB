# Implementation Plan: Event Sourcing / CQRS change-feed bridge

**Branch**: `025-es-cqrs-bridge` | **Date**: 2027-01-01 | **Spec**: [spec.md](spec.md)

## Summary

Extend optional `SharpCoreDB.EventSourcing` with a mapper, checkpoint stores and subscriber adapter that
consume the SharpCoreDB.Client change-feed API, and extend `SharpCoreDB.Projections` with a bridge for
commit-sequence catch-up and rebuild. Add persistent demo and docs.

## Constitution Check

- Optional/native: lives in separate EventSourcing/Projections packages; core `SharpCoreDB` gets no new
  dependency; net11/C#15 only. PASS.
- Durability: persistent stores use explicit SharpCoreDB table writes with flush + force-save; no storage
  format change. PASS.
- Verification: named tests for mapping, batching, resume/dedupe, resync, persistence, catch-up/rebuild. PASS.

## Structure

```text
specs/025-es-cqrs-bridge/
src/SharpCoreDB.Client/SharpCoreDBConnection.ChangeNotifications.cs  (ISharpCoreDbChangeFeedSource)
src/SharpCoreDB.EventSourcing/ChangeFeedEventMapping.cs
src/SharpCoreDB.EventSourcing/ChangeFeedCheckpoint.cs
src/SharpCoreDB.EventSourcing/ChangeFeedSubscriberAdapter.cs
src/SharpCoreDB.Projections/ChangeFeedProjectionBridge.cs
tests/SharpCoreDB.EventSourcing.Tests/ChangeFeedBridgeTests.cs
tests/SharpCoreDB.Projections.Tests/ChangeFeedProjectionBridgeTests.cs
Examples/EventSourcing/OrderManagement.ChangeFeedDemo/
docs/cqrs/CHANGE_FEED_BRIDGE.md
```

## Tasks

- [X] T001 Define mapping/versioning and `ISharpCoreDbChangeFeedSource`.
- [X] T002 Implement in-memory and SharpCoreDB persistent change-feed checkpoint stores.
- [X] T003 Implement `ChangeFeedSubscriberAdapter` batching, resume, dedupe, ResyncRequired and metrics.
- [X] T004 Implement projection catch-up/rebuild bridge.
- [X] T005 Add tests for mapping, batch, resume, resync, persistence, catch-up and rebuild.
- [X] T006 Add persistent change-feed demo, docs, changelog and feature matrix.
