# Change notifications (server feature 023, epic #1230)

SharpCoreDB.Server can notify authenticated clients when committed transactions change a table or the
result of a watched query. The feature is **opt-in and off by default** (`Notifications:Enabled = false`).
It adds no dependency to the core `SharpCoreDB` package; capture, queues and retention live in
`SharpCoreDB.Server.Core`, and the client API lives in `SharpCoreDB.Client`.

## Design

- **Capture** — server write paths (gRPC, PostgreSQL wire, binary protocol, WebSocket) inspect write
  statements only when the database feed is enabled. Statements inside a transaction buffer
  `CapturedChange` entries on the session; nothing is published until the storage/MVCC commit succeeds.
  Rollback discards the buffer. Autocommit writes publish after the write returns.
- **Feed** — `DatabaseInstance.Changes` is a per-database `ChangeFeed`. It assigns **one commit sequence per
  committed transaction**, preserves statement order inside the transaction, stores a bounded retention
  window (`Notifications:RetentionSize`, default 1024 events) and fans out to matching subscribers.
- **Subscriptions** — table or `SELECT` subscriptions filter by tenant, operation kinds
  (`Insert`, `Update`, `Delete`, `Truncate`, `Ddl`), changed columns and a `WHERE` predicate. Query
  subscriptions derive dependent tables from `FROM`/`JOIN` and use the query predicate as a coarse
  pre-filter (SqlDependency-style invalidation). A `DROP`/`ALTER` DDL event removes subscriptions for the
  affected table.
- **Backpressure** — each subscriber has a bounded channel (`Notifications:QueueCapacity`, default 256).
  `DropAndResync` drops the overflow and raises `ResyncRequired`; `Disconnect` closes the stream;
  `Block` keeps the non-blocking overflow fallback so a slow subscriber can never stall a writer.
- **Resume** — a subscription with `ResumeCommitSeq` replays retained matching events after that sequence.
  If the sequence predates the retention window (or is ahead of the feed), the stream emits
  `ResyncRequired` instead of silently skipping events. Retention is in memory and resets on restart.
- **Delivery** — gRPC server-streaming `Subscribe` / `SubscribeChanges` with heartbeat and explicit
  `Unsubscribe`; WebSocket `Subscribe` / `Unsubscribe` / `Notification` frames over HTTPS; PostgreSQL wire
  auto-`NOTIFY` on `scdb_changes_<lowercase-table>` with a JSON payload. Existing manual
  `LISTEN`/`NOTIFY` behaviour is unchanged.

## Configuration

```json
{
  "Server": {
    "Notifications": {
      "Enabled": false,
      "RetentionSize": 1024,
      "QueueCapacity": 256,
      "HeartbeatSeconds": 15,
      "BackpressurePolicy": "DropAndResync",
      "PgAutoNotify": true,
      "NodeId": "node-a"
    }
  }
}
```

`Notifications:Enabled` is required for capture and subscriptions; otherwise `Subscribe` fails with
`FailedPrecondition`. Transport security is unchanged: gRPC and WebSocket are served over the server's
TLS-only endpoints (minimum TLS 1.2 configured by `Security:MinimumTlsVersion`), and PostgreSQL wire
continues to require TLS.

## gRPC and client SDK

The protobuf contract is in `SharpCoreDB.Server.Protocol/Protos/sharpcoredb.proto`:

- `Subscribe(SubscribeRequest) returns (stream ChangeNotification)`
- `SubscribeChanges(SubscribeRequest) returns (stream ChangeNotification)` (alias used by earlier previews)
- `Unsubscribe(UnsubscribeRequest) returns (UnsubscribeResponse)`

`ChangeNotification` carries `commit_seq`, `database`, `table_name`, `operation`, `primary_key`,
`old_values`/`new_values` maps, `subscription_id`, `resync_required`, timestamp and `origin_node`.

```csharp
await using var connection = new SharpCoreDBConnection(connectionString);
await connection.OpenAsync(ct);

await foreach (var change in connection.SubscribeAsync("orders", ChangeKinds.All, cancellationToken: ct))
{
    Console.WriteLine($"{change.CommitSeq} {change.Operation} {change.PrimaryKey}");
}

// SqlDependency-style callback wrapper
await using var handle = connection.OnChange("orders", change =>
{
    Console.WriteLine($"changed: {change.Table} {change.Operation}");
});
```

`SubscribeQueryAsync("SELECT * FROM orders WHERE status = 'open'", ...)` subscribes using the query's
dependent tables and predicate; `UnsubscribeAsync(subscriptionId)` ends a server-side stream.

## PostgreSQL auto-channels

On a committed table change the server publishes to PostgreSQL channel
`scdb_changes_<table.ToLowerInvariant()>` with a compact JSON payload containing `commit_seq`, `database`,
`table`, `operation`, `primary_key` and `origin_node`. Clients opt in with `LISTEN scdb_changes_orders`.

## Observability

- `GetMetrics` includes `sharpcoredb.notifications.subscriptions.active`,
  `notifications.events.published`, `notifications.events.delivered`, `notifications.events.dropped` and
  `notifications.resync_required`.
- Detailed health reports `change_notifications`: `disabled`, `healthy` or `degraded` when drops occurred.
- Payload limits: retention and queue sizes bound memory per database; row images are optional and only
  built for writes captured while notifications are enabled.

## Security

- gRPC `Subscribe`/`SubscribeChanges`/`Unsubscribe` are mapped to `Permission.Read` in RBAC and to
  `DatabasePermission.Select` in the tenant/grant interceptor.
- Subscription registration is bound to the session's database and tenant; events carry the producing
  tenant and are filtered against the subscriber's tenant. Disconnecting a session or stream removes its
  subscriptions. No plain-HTTP endpoint is introduced.

## Verification

Acceptance rows and tests live in `specs/023-change-notifications/spec.md` and
`tests/SharpCoreDB.Server.IntegrationTests`:

- `ChangeNotificationTests` — insert commit, rollback, multi-statement order, query predicate, unauthorized,
  disconnect cleanup, resume within/beyond retention, restart, backpressure policies, cross-node de-dup,
  PG auto-notify and DDL subscription cleanup.
- `WebSocketChangeNotificationTests` — authenticated Subscribe and pushed Notification over the HTTPS
  WebSocket handler.

## Limits and trade-offs

- Retention and commit sequence are per process; restarting a node resets them and causes a resume token
  from before the restart to be treated as beyond retention.
- Change capture is best-effort with respect to unsupported SQL shapes: multi-row/unsupported INSERT forms
  still emit an Insert notification without row images. Capturing errors never fail the client write.
- Predicate filtering is a coarse pre-filter on the before/after row images; consumers that need exact
  result-set semantics should re-query on notification.
- Query subscriptions invalidate on dependent-table changes; they do not evaluate joins/aggregates
  precisely.
