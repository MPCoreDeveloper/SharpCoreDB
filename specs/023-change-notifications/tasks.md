# Tasks: Secure change notification service

**Input**: Design documents from `specs/023-change-notifications/`

- [X] T001 Add `Notifications` configuration (off by default), proto subscription RPCs/messages and client SDK types.
- [X] T002 Implement `ChangeFeed` registry, filters, queues, retention, commit sequence, cleanup and metrics/health.
- [X] T003 Implement SQL capture and session pending-change buffering; wire gRPC, PG wire and WebSocket write/commit/rollback paths.
- [X] T004 Implement gRPC streaming subscription, WebSocket Subscribe/Unsubscribe push and PG auto-NOTIFY bridge.
- [X] T005 Add tests for all acceptance rows, backpressure, cross-node de-dup, PG auto-notify, WebSocket, client SDK surface and docs.
- [X] T006 Add `docs/server/CHANGE_NOTIFICATIONS.md`, changelog, feature matrix and `Examples/Server/SharpCoreDB.ChangeNotificationsSample`; run notification test groups green.
