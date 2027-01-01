# Implementation Plan: Secure change notification service

**Branch**: `023-change-notifications` | **Date**: 2027-01-01 | **Spec**: [spec.md](spec.md)

## Summary

Add a per-database change feed with commit-sequence retention, bounded subscriber queues, table/query filters, session-bound lifecycle and secure delivery over gRPC, HTTPS WebSocket and PostgreSQL auto-NOTIFY channels, plus a SharpCoreDB.Client subscription API.

## Technical Context

**Stack**: C# 15 / .NET 11, gRPC/protobuf, ASP.NET Core WebSockets, xUnit v3
**Core dependencies**: none added; `ChangeFeed` lives in `SharpCoreDB.Server.Core`; client additions in existing `SharpCoreDB.Client`
**Capture point**: server write paths buffer captured row changes on `ClientSession`; `ChangeFeed.PublishCommitted` runs only after successful engine commit; rollback clears pending events. Feature is off by default.
**Security**: existing JWT/certificate interceptor, RBAC Read mapping, tenant policy and database grants; tenant id on subscription/event; TLS-only server endpoints unchanged.

## Constitution Check

- Security/durability: no plain HTTP, existing auth/TLS unchanged, rollback never emits, writer never blocks on subscriber. PASS.
- SQLite compatibility: no SQL semantics changed. PASS.
- Measured performance: opt-in default off; capture check is a cheap enabled test; bounded `TryWrite` delivery; no unmeasured claims. PASS.
- Verified quality: acceptance rows mapped to named tests; red-to-green and canaries. PASS.
- Optional capability: `Notifications:Enabled=false` default; optional client API; no core dependency. PASS.

## Structure

```text
specs/023-change-notifications/
src/SharpCoreDB.Server.Core/Notifications/ChangeFeed.cs
src/SharpCoreDB.Server.Core/Notifications/ChangeCapture.cs
src/SharpCoreDB.Server.Core/Notifications/ChangeSqlInspector.cs
src/SharpCoreDB.Server.Core/DatabaseService.cs
src/SharpCoreDB.Server.Core/WebSockets/WebSocketHandler.cs
src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs
src/SharpCoreDB.Server.Core/SessionManager.cs
src/SharpCoreDB.Server.Core/Configuration/ServerConfiguration.cs
src/SharpCoreDB.Server.Protocol/Protos/sharpcoredb.proto
src/SharpCoreDB.Client/ChangeNotifications.cs
tests/SharpCoreDB.Server.IntegrationTests/ChangeNotificationTests.cs
docs/server/CHANGE_NOTIFICATIONS.md
```

## Tasks

- [X] T001 Add `Notifications` configuration (off by default), proto subscription RPCs/messages and client SDK types.
- [X] T002 Implement `ChangeFeed` registry, filters, queues, retention, commit sequence, cleanup and metrics/health.
- [X] T003 Implement SQL capture and session pending-change buffering; wire gRPC, PG wire and WebSocket write/commit/rollback paths.
- [X] T004 Implement gRPC streaming subscription, WebSocket Subscribe/Unsubscribe push and PG auto-NOTIFY bridge.
- [X] T005 Add tests for all acceptance rows, slow-consumer/backpressure, cross-node de-dup, PG auto-notify, WebSocket and client SDK surface.
- [X] T006 Add docs, changelog, feature matrix and example; validate build/tests/canaries.
