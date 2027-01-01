# Tasks: Cross-node notification fan-out

**Input**: Design documents from `specs/024-cross-node-fanout/`

- [X] T001 Add `CrossNodeFanOutConfiguration` / `PeerNodeConfiguration`, validation and proto peer RPCs.
- [X] T002 Implement `NotificationFanOutService` peer stream with key auth, resume replay and loop prevention.
- [X] T003 Implement `CrossNodeFanOutService` background pull/reconnect workers and apply remote events.
- [X] T004 Wire server host, metrics, health and interceptor configuration.
- [X] T005 Add `CrossNodeFanOutTests` (7 tests) and run them green.
- [X] T006 Document design, acceptance, configuration and failure handling.
