# Tasks: Event Sourcing / CQRS change-feed bridge

**Input**: Design documents from `specs/025-es-cqrs-bridge/`

- [X] T001 Add change-feed event mapper, payload/metadata v1 and `ISharpCoreDbChangeFeedSource`.
- [X] T002 Add in-memory and SharpCoreDB persistent checkpoint stores.
- [X] T003 Add `ChangeFeedSubscriberAdapter` with transaction batching, resume/dedupe and resync handling.
- [X] T004 Add `ChangeFeedProjectionBridge` catch-up/rebuild from commit sequence.
- [X] T005 Add five EventSourcing tests and two Projections tests; run both groups green.
- [X] T006 Add `Examples/EventSourcing/OrderManagement.ChangeFeedDemo` and docs.
