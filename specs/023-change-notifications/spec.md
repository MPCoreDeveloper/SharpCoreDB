# Feature Specification: Secure change notification service

**Feature Branch**: `023-change-notifications`

**Created**: 2027-01-01

**Status**: Implemented

**Input**: Work through epic #1230 and child issues #1231-#1243 using Spec Kit.

## User Scenarios & Testing

### User Story 1 - Table and query change subscriptions (Priority: P1)

A client subscribes to a table or a query over a session and receives commit-time change events (operation, commit sequence, primary key and optional old/new row images). Rolled-back transactions never emit events; events for a table stay in commit order.

**Independent Test**: Subscribe over gRPC, write/commit, receive event; rollback emits nothing; query predicate filters unrelated changes; reconnect with a resume token replays missed events or receives `ResyncRequired`.

### User Story 2 - Secure delivery and lifecycle (Priority: P2)

Delivery only happens over authenticated TLS endpoints, honours tenant/database/table permissions, cleans up on disconnect, never lets a slow subscriber block writers and enforces bounded queues.

**Independent Test**: Unauthorized subscribe is rejected; disconnect removes registry state; a full subscriber queue drops and signals resync without delaying the writer.

### User Story 3 - Client SDK and optional transports (Priority: P3)

`SharpCoreDB.Client` exposes `SubscribeAsync` as `IAsyncEnumerable` and `OnChange`. A WebSocket stream over HTTPS can subscribe/unsubscribe/push notifications. PostgreSQL `LISTEN` clients receive auto-`NOTIFY` on `scdb_changes_<table>`.

**Independent Test**: Client SDK receives a change; WebSocket receives a notification; PG `LISTEN` receives auto channel payload. Feature configuration (`Notifications:*`) defaults off.

## Requirements

- **FR-001**: Change capture buffers per transaction and publishes only after commit, in statement order, never for rollback.
- **FR-002**: Per-database registry supports table and query subscriptions, operation/column/predicate filters, and tenant/database isolation.
- **FR-003**: Subscriber queues are bounded; overflow never blocks a writer and applies DropAndResync, Disconnect or non-blocking Block fallback.
- **FR-004**: gRPC server-streaming `Subscribe`/`SubscribeChanges` supports heartbeat, resume token and explicit unsubscribe; auth/RBAC/grant checks apply.
- **FR-005**: Retention window replays missed events on resume; beyond it emits explicit `ResyncRequired`.
- **FR-006**: Subscription state is removed when session or stream ends; no leaks.
- **FR-007**: Client SDK provides `SubscribeAsync` and `OnChange`; WebSocket supports Subscribe/Unsubscribe/Notification frames over HTTPS only; PG bridge publishes `scdb_changes_<table>`.
- **FR-008**: `Notifications:*` configuration, metrics and health integration; feature optional and off by default.
- **FR-009**: Docs, changelog, feature matrix, example and tests cover acceptance rows; durability canaries stay green.

## Acceptance and state checklist

Invariants
- [x] I1: No notification for rolled-back work; events for one table in commit order.
- [x] I2: No cross-database/cross-tenant data; unauthorized subscription rejected.
- [x] I3: A slow/dead subscriber never blocks, slows or fails a writer commit.
- [x] I4: Subscription registry/channel cleaned on session/stream end; no plain-HTTP delivery.

Reference rows (SQL Server SqlDependency / PostgreSQL LISTEN/NOTIFY)
| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| 1 | Subscribe table t, INSERT + commit | one Insert notification with PK | `Subscribe_InsertCommit_ReceivesInsertWithPrimaryKey` |
| 2 | Same, transaction rolled back | no notification | `Subscribe_Rollback_ReceivesNothing` |
| 3 | Multi-statement transaction touching t | events after commit in statement order | `Subscribe_MultiStatementCommit_DeliversInStatementOrder` |
| 4 | Query subscription WHERE a=1; change row a=2 | no notification | `SubscribeQuery_PredicatePrefilter_FiltersUnrelatedChange` |
| 5 | Unauthorized user subscribes | permission error | `Subscribe_Unauthorized_IsRejected` |
| 6 | Subscriber disconnects mid-stream | registry entry removed, writers unaffected | `Subscribe_Disconnect_RemovesRegistryEntry` |
| 7 | Reconnect with resume token in retention | missed events replayed | `Subscribe_ResumeWithinRetention_ReplaysMissed` |
| 8 | Reconnect beyond retention | ResyncRequired | `Subscribe_ResumeBeyondRetention_EmitsResyncRequired` |
| 9 | Server restart | subscriptions gone, resume token valid within retention (in-memory retention documented) | `ServerRestart_DropsSubscriptions` |

State checklist: registry, per-subscriber queue, commit sequence, retention buffer — rollback discards pending, commit increments once, reopen clears in-memory subscriptions/retention (documented), DROP/ALTER drops subscriptions for affected table, database drop removes registry.
