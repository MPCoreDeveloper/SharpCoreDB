# Feature Specification: Cross-node notification fan-out

**Feature Branch**: `024-cross-node-fanout`

**Created**: 2027-01-01

**Status**: Implemented

**Input**: Epic #1244 and child issues #1245-#1249.

## User Scenarios & Testing

### User Story 1 - Remote committed changes reach local subscribers (Priority: P1)

A subscriber connected to node B receives a committed change made on node A in commit/statement order.
Rolled-back work never crosses nodes, and events received from a node are never re-broadcast.

**Independent Test**: Two-node integration applies committed inserts in order and ignores a rolled-back
transaction.

### User Story 2 - Secure peer stream with resume and loop prevention (Priority: P1)

A peer stream is served only over TLS (`https://` endpoint required), authenticates with a strong shared
peer key, can resume from a commit sequence, and signals `ResyncRequired` when the resume token is outside
retention.

**Independent Test**: Wrong key is rejected; looped/external events are not forwarded; reconnect sends the
last observed commit sequence.

### User Story 3 - Configuration, metrics and failure isolation (Priority: P2)

Fan-out is off by default, has configuration validation, exposes metrics and health reporting, and a
slow/dead peer never stalls local writers.

**Independent Test**: Dead peer records stream errors while a local writer completes; slow subscriber
overflows without blocking writers; metrics report connected streams, received/duplicate events and lag.

## Requirements

- **FR-001**: Propagate committed `ChangeEvent`s between nodes using the existing per-database change feed; no second change log.
- **FR-002**: Preserve per-origin ordering; de-duplicate by origin node + commit sequence + primary key + operation; never re-broadcast received events.
- **FR-003**: Peer transport uses TLS >= 1.2 only; plain HTTP endpoints are rejected; peer API key required.
- **FR-004**: Reconnect with resume token; within retention replay missed events, beyond retention emit `ResyncRequired`.
- **FR-005**: Tenant/database isolation preserved on receiving node; only local hosted database feeds receive events.
- **FR-006**: Configuration, metrics, health check and bounded buffers; dead/slow peers never block local writes.
- **FR-007**: Tests cover config validation, auth, loop prevention, ordering, rollback, reconnect/heal, slow peer and dead peer.

## Acceptance and state checklist

Invariants
- [x] I1: No event for rolled-back work; per-origin ordering preserved.
- [x] I2: No cross-tenant leakage; external events are not forwarded again (no loops).
- [x] I3: A dead or slow peer never stalls local writers.

Reference rows
| # | Statement/state | Reference result | Test name |
|---|---|---|---|
| 1 | Configure plain HTTP peer or weak key | validation rejects | `CrossNodeFanOutConfiguration_RejectsPlainHttpAndWeakKey` |
| 2 | Peer stream with wrong API key; external event in source feed | permission denied; loop event not forwarded | `PeerStream_WrongApiKeyIsRejectedAndLoopEventsAreNotForwarded` |
| 3 | Two nodes, two committed inserts | node B receives in order with origin node-a | `MultiNode_OrdersAndAppliesRemoteEventsToLocalSubscriptions` |
| 4 | Transaction rolled back on node A | no event on node B | `MultiNode_RolledBackWorkIsNeverForwarded` |
| 5 | Stream ends, node reconnects | next request carries resume commit seq; later event arrives | `MultiNode_ReconnectUsesResumeTokenAndHealsPartition` |
| 6 | Slow subscriber on node B plus many node A writes | writers stay unblocked | `MultiNode_SlowPeerNeverStallsLocalWriter` |
| 7 | Dead peer | stream errors recorded, local write succeeds | `MultiNode_DeadPeerDoesNotStallLocalWriterAndRecordsFailure` |

State checklist: peer stream subscriptions, per-peer resume sequence and metrics; restart clears stream
state and reconnects using the last persisted local sequence (0 after restart); loop prevention filters
external `OriginNode`; no on-disk format change.
