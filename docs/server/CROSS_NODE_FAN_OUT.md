# Cross-node notification fan-out (feature 024, epic #1244)

Optional fan-out propagates committed table changes from one SharpCoreDB.Server node to subscribers on
another node. It is **off by default** (`Server:Notifications:CrossNode:Enabled = false`), reuses the
per-database `ChangeFeed` event model and adds no dependency to the core `SharpCoreDB` package.

## Design, ordering and de-duplication (#1245)

- **Source of truth** — each node's per-database `ChangeFeed` is the only change log; fan-out does not
  create a second log. A peer stream exposes only events whose `OriginNode` equals the serving node's
  `Notifications:NodeId`; events received from another node are applied locally but never re-broadcast.
  This prevents loops in ring or mesh topologies.
- **Event identity** — `(origin node id, commit sequence, primary key, operation)`. `ChangeFeed.PublishExternal`
  rejects duplicates and self-origin events, increments duplicate metrics and preserves the original
  `OriginNode` (and tenant) on the locally delivered event. The retention window also keeps external
  events visible for local resume tokens.
- **Ordering** — per database/table ordering follows the originating node's commit sequence and statement
  order inside a transaction. There is no global total order across nodes (non-goal).
- **No rolled-back work** — only committed transactions enter the feed; a rollback discards pending
  changes before any peer can see them.
- **Tenant and database isolation** — peer streams are scoped to one database name. Events carry
  `TenantId`; local subscriptions still filter by tenant, so a remote event cannot cross tenants.
  Receiving nodes only apply events to a locally hosted database with change notifications enabled.

## Peer transport over TLS (#1246)

- A separate gRPC service `NotificationFanOut` exposes
  `StreamChanges(PeerChangeStreamRequest) returns (stream ChangeNotification)`.
- Every configured peer endpoint must be an absolute `https://` URI (plain HTTP is rejected by
  `CrossNodeFanOutConfiguration.Validate`). The host's normal Kestrel TLS configuration (minimum TLS 1.2)
  applies; peer calls never use a plaintext endpoint.
- Peers authenticate with the shared `Notifications:CrossNode:PeerApiKey` (at least 16 characters,
  compared in constant time inside the service). The interceptor treats the peer method as public for JWT
  purposes because the service itself enforces the peer key.
- `CrossNodeFanOutService` pulls one stream per peer/database. On stream end or failure it reconnects after
  `ReconnectDelayMilliseconds` using the last observed remote commit sequence as `ResumeCommitSeq`. The
  serving node replays retained events after that sequence; if it is outside retention it emits
  `ResyncRequired` instead of silently skipping.

## Applying remote events (#1247)

`CrossNodeFanOutService` maps each incoming `ChangeNotification` (operation, old/new images, tenant,
origin node, commit sequence) to a `ChangeEvent` and calls `database.Changes.PublishExternal`. The event is
then delivered through the same bounded subscriber queues, filters, backpressure policies and metrics as a
local event. The remote `NotificationFanOutService` subscription uses wildcard table/tenant filtering;
public client subscriptions remain tenant-bound.

## Configuration, metrics and failure handling (#1248)

```json
{
  "Server": {
    "Notifications": {
      "Enabled": true,
      "NodeId": "node-b",
      "CrossNode": {
        "Enabled": true,
        "PeerApiKey": "at-least-16-character-shared-secret",
        "ReconnectDelayMilliseconds": 2000,
        "PeerQueueCapacity": 2048,
        "Peers": [
          { "Name": "node-a", "Endpoint": "https://node-a:5001" }
        ]
      }
    }
  }
}
```

- `CrossNodeFanOutService.GetMetrics()` exposes configured peers, connected streams, events received,
  duplicates, maximum resume lag, resync signals, stream errors and last error timestamp.
- `GetPeerStatuses()` exposes per peer/database connection and resume state.
- `GetMetrics` gRPC adds `sharpcoredb.notifications.cross_node.connected_streams`,
  `.events_received`, `.events_duplicates`, `.max_resume_lag` and `.stream_errors`.
- Health check adds `cross_node_fan_out`: `disabled` when the feature is off, otherwise `healthy`.
- **Failure isolation** — local writers never wait for peers: outbound pulls and inbound peer writers run on
  their own tasks; subscriber queues are bounded and drop/resync on overflow. A dead peer only records
  stream errors and retries; local writes and subscriptions continue. A slow/dead peer cannot stall the
  local commit path.

## Multi-node test matrix (#1249)

`tests/SharpCoreDB.Server.IntegrationTests/CrossNodeFanOutTests.cs`:

| Behaviour | Test |
|---|---|
| HTTPS-only endpoint and peer key length validation | `CrossNodeFanOutConfiguration_RejectsPlainHttpAndWeakKey` |
| Wrong peer key rejected; external/looped events not forwarded | `PeerStream_WrongApiKeyIsRejectedAndLoopEventsAreNotForwarded` |
| Two-node ordering and local subscription delivery | `MultiNode_OrdersAndAppliesRemoteEventsToLocalSubscriptions` |
| Rollback never crosses nodes | `MultiNode_RolledBackWorkIsNeverForwarded` |
| Partition/heal reconnect carries resume token | `MultiNode_ReconnectUsesResumeTokenAndHealsPartition` |
| Slow peer never stalls writers | `MultiNode_SlowPeerNeverStallsLocalWriter` |
| Dead peer failure isolation and error metrics | `MultiNode_DeadPeerDoesNotStallLocalWriterAndRecordsFailure` |

Durability canaries (`ReopenRoundTripMatrixTests`, WAL/crash-consistency) are unaffected because no storage
format or transaction path changed; fan-out is in-memory delivery only.
