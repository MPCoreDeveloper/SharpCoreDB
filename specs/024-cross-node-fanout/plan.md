# Implementation Plan: Cross-node notification fan-out

**Branch**: `024-cross-node-fanout` | **Date**: 2027-01-01 | **Spec**: [spec.md](spec.md)

## Summary

Add an optional peer-to-peer change fan-out to SharpCoreDB.Server: configure HTTPS peer endpoints and a
shared peer key; each node pulls local events from peers through a TLS gRPC stream, de-duplicates by
origin/commit/pk/operation and applies them to the matching local database's `ChangeFeed`. Metrics, health
and failure isolation keep dead/slow peers from affecting local writers.

## Constitution Check

- Security: TLS-only peer endpoints, constant-time peer key check, service public for JWT only because it
  enforces the peer key itself; tenant/database isolation preserved. PASS.
- Durability: no storage/transaction/WAL changes; fan-out is in-memory delivery. PASS.
- Optional: `Notifications:CrossNode:Enabled=false` default; no core package dependency. PASS.
- Verification: named tests for config, auth, ordering, rollback, reconnect, slow/dead peers. PASS.

## Structure

```text
specs/024-cross-node-fanout/
src/SharpCoreDB.Server.Protocol/Protos/sharpcoredb.proto  (NotificationFanOut service + PeerChangeStreamRequest + tenant_id)
src/SharpCoreDB.Server.Core/Notifications/NotificationFanOutService.cs
src/SharpCoreDB.Server.Core/Notifications/CrossNodeFanOutService.cs
src/SharpCoreDB.Server.Core/Notifications/ChangeFeed.cs
src/SharpCoreDB.Server.Core/Configuration/ServerConfiguration.cs
src/SharpCoreDB.Server.Core/DatabaseService.cs / HealthCheckService.cs / Grpc/GrpcAuthorizationInterceptor.cs
src/SharpCoreDB.Server/Program.cs
tests/SharpCoreDB.Server.IntegrationTests/CrossNodeFanOutTests.cs
docs/server/CROSS_NODE_FAN_OUT.md
```

## Tasks

- [X] T001 Add `CrossNodeFanOutConfiguration` / `PeerNodeConfiguration`, validation and proto peer RPCs.
- [X] T002 Implement `NotificationFanOutService` with TLS-only config, peer key auth, wildcard feed subscription, retention resume and no re-broadcast.
- [X] T003 Implement `CrossNodeFanOutService` background pull workers, reconnect/resume, external event apply, metrics and failure isolation.
- [X] T004 Wire server host, metrics, health and interceptor public-method exception for peer auth.
- [X] T005 Add multi-node tests covering config/auth/loop/order/rollback/reconnect/slow/dead peers.
- [X] T006 Add design doc, changelog and feature matrix.
