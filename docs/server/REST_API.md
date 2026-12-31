# SharpCoreDB Server — REST API Reference

**Base URL:** `https://localhost:8443/api/v1`  
**Protocol:** HTTPS only (TLS 1.2+)  
**Auth:** JWT Bearer token (except health endpoints)  
**Content-Type:** `application/json`

---

## Authentication

All endpoints (except health) require a JWT Bearer token:

```
Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9...
```

Repeated failed logins are throttled per principal: five failures inside five minutes lock that username for
60 seconds, after which `POST /api/v1/auth/login` answers `429` with `Retry-After: <seconds>` and
`code: LOGIN_THROTTLED` (a correct password is refused while the lockout lasts; a success clears the counter).

---

## Request limits

Every protocol applies the same limits (`SharpCoreDB.Server.Core.RequestLimits`), before the parser runs:

| Limit | Value | Response |
|---|---|---|
| Single statement | 1 048 576 characters | `400 SQL_TOO_LONG` (gRPC `InvalidArgument`) |
| Batch | 1 000 statements / 4 MiB combined | `400 BATCH_TOO_LARGE` (gRPC `InvalidArgument`) |

An empty or whitespace-only `sql` answers `400 INVALID_SQL` on `/query` and `/execute`.

---

## Endpoints

### POST `/api/v1/query`

Execute a SELECT query and return results as JSON.

**Request:**

```json
{
  "sql": "SELECT * FROM users WHERE age > 25",
  "database": "appdb",
  "parameters": {
    "@minAge": 25
  },
  "timeoutMs": 30000
}
```

| Field | Type | Required | Default | Description |
|-------|------|----------|---------|-------------|
| `sql` | string | ✅ | — | SQL SELECT statement |
| `database` | string | — | `master` | Target database |
| `parameters` | object | — | `null` | Named query parameters |
| `timeoutMs` | int | — | `30000` | Query timeout (ms) |

**Columns are always described.** `columns` comes from the result rows when there are any, and from the statement's
projection (resolved against the live schema) when the result set is empty — so a filter that matches nothing still
reports `id`, `name`, `age` with their real types and correct `ordinal` values, and a client can render headers and
tell "no rows" from "the query failed". A `WHERE` clause the engine cannot evaluate (`MATCH … AGAINST`) is an error
(`500 QUERY_ERROR`, `details` carrying `WHERE predicate is not supported: …`), never an empty result set.

**Response (200):**

```json
{
  "columns": [
    { "name": "id", "type": "Int32", "nullable": true },
    { "name": "name", "type": "String", "nullable": true },
    { "name": "age", "type": "Int32", "nullable": true }
  ],
  "rows": [
    [2, "Bob", 28],
    [3, "Charlie", 35]
  ],
  "rowsAffected": 2,
  "executionTimeMs": 1.23
}
```

---

### POST `/api/v1/execute`

Execute a non-query SQL statement (INSERT, UPDATE, DELETE, CREATE TABLE, etc.).

**Request:**

```json
{
  "sql": "INSERT INTO users VALUES (4, 'Dave', 'dave@example.com')",
  "database": "appdb"
}
```

| Field | Type | Required | Default | Description |
|-------|------|----------|---------|-------------|
| `sql` | string | ✅ | — | SQL statement |
| `database` | string | — | `master` | Target database |
| `parameters` | object | — | `null` | Named parameters |
| `timeoutMs` | int | — | `30000` | Timeout (ms) |

**Response (200):**

```json
{
  "rowsAffected": 0,
  "executionTimeMs": 0.87
}
```

---

### POST `/api/v1/batch`

Execute multiple SQL statements in a single request. Uses `ExecuteBatchSQL` for storage engine persistence.

**Request:**

```json
{
  "database": "appdb",
  "statements": [
    "INSERT INTO users VALUES (5, 'Eve', 'eve@example.com')",
    "INSERT INTO users VALUES (6, 'Frank', 'frank@example.com')",
    "INSERT INTO users VALUES (7, 'Grace', 'grace@example.com')"
  ],
  "transactional": false
}
```

| Field | Type | Required | Default | Description |
|-------|------|----------|---------|-------------|
| `statements` | string[] | ✅ | — | SQL statements to execute |
| `database` | string | — | `master` | Target database |
| `transactional` | bool | — | `false` | Wrap in transaction |

**Response (200):**

```json
{
  "statementsExecuted": 3,
  "totalExecutionTimeMs": 2.15,
  "success": true
}
```

**Error (400):**

```json
{
  "error": "No statements",
  "code": "EMPTY_BATCH",
  "details": "Batch requires at least one statement"
}
```

---

### GET `/api/v1/schema?database=appdb&includeScripts=false`

Get the database schema — tables, columns, the key identity a client needs to stage an edit, and each table's
constraints. The payload is built from the same reader the gRPC `GetSchema` RPC uses (`SchemaCatalog`), so the two
protocols cannot describe the same database differently.

| Parameter | Type | Required | Default | Description |
|-----------|------|----------|---------|-------------|
| `database` | query string | — | `master` | Database name |
| `includeScripts` | query bool | — | `false` | Include a round-trip `createTableScript` per table (issue #574) |

**Response (200):**

```json
{
  "database": "appdb",
  "tables": [
    {
      "name": "users",
      "type": "TABLE",
      "columns": [
        { "name": "id", "type": "INTEGER", "nullable": false, "ordinal": 0, "isPrimaryKey": true, "isUnique": false, "isAutoIncrement": true, "defaultValue": null, "defaultExpression": null },
        { "name": "name", "type": "TEXT", "nullable": true, "ordinal": 1, "isPrimaryKey": false, "isUnique": false, "isAutoIncrement": false, "defaultValue": null, "defaultExpression": null },
        { "name": "email", "type": "TEXT", "nullable": true, "ordinal": 2, "isPrimaryKey": false, "isUnique": true, "isAutoIncrement": false, "defaultValue": null, "defaultExpression": null }
      ],
      "constraints": [
        { "name": "PRIMARY_KEY:users", "type": "PRIMARY KEY", "columns": ["id"], "expression": null, "referencedTable": null, "referencedColumns": [], "referencedConstraint": null, "onUpdate": "NO ACTION", "onDelete": "NO ACTION" },
        { "name": "UNIQUE:users:email", "type": "UNIQUE", "columns": ["email"], "expression": null, "referencedTable": null, "referencedColumns": [], "referencedConstraint": null, "onUpdate": "NO ACTION", "onDelete": "NO ACTION" },
        { "name": "FOREIGN_KEY:users:team_id:teams", "type": "FOREIGN KEY", "columns": ["team_id"], "expression": "REFERENCES \"teams\"(\"id\")", "referencedTable": "teams", "referencedColumns": ["id"], "referencedConstraint": "PRIMARY_KEY:teams", "onUpdate": "RESTRICT", "onDelete": "CASCADE" }
      ],
      "rowIdColumn": null,
      "createTableScript": null
    },
    {
      "name": "audit_log",
      "type": "TABLE",
      "columns": [
        { "name": "message", "type": "TEXT", "nullable": true, "ordinal": 0, "isPrimaryKey": false, "isUnique": false, "isAutoIncrement": false, "defaultValue": null, "defaultExpression": null }
      ],
      "constraints": [],
      "rowIdColumn": "_rowid",
      "createTableScript": null
    }
  ],
  "lastUpdated": "2026-12-04T14:30:00Z"
}
```

- `ordinal` is the zero-based position of the column, and also its index in `columns`.
- `type` is `TABLE`, or `VIEW` for a view (issue #570).
- `rowIdColumn` is the documented stable locator (`_rowid`) for a directory table **without** a declared key, and
  `null` otherwise — a client must not offer key-based editing for a keyless single-file table, which has none.
- `constraints` is the same list `information_schema.table_constraints` and gRPC
  `SchemaRequest.include_constraints` answer, including a foreign key's target, referenced key and
  `ON UPDATE`/`ON DELETE` rules (issue #574). `type` uses the SQL spelling.
- `createTableScript` is a `CREATE TABLE` that recreates the table from metadata, and is only filled when
  `includeScripts=true`; executing it against a fresh database produces the same table (issue #574).
- `rowCount` is part of the payload contract but is **not populated** by this endpoint (it would cost a scan per
  table); read a count with `SELECT COUNT(*)` instead.
- Indexes are not repeated here — read them through SQL (`information_schema.indexes`) or the gRPC
  `SchemaRequest.include_indexes` flag ([`../manual/server.md`](../manual/server.md) §9.7).

---

### GET `/api/v1/databases`

List the hosted databases **the caller may read**. The list is filtered by the same tenant/grant policy as a
read, so a user scoped to one database does not see the other tenants' database names (`GET /api/v1/schema`
for a database outside the caller's scope answers `403`).

**Response (200):**

```json
{
  "databases": [
    { "name": "master", "isSystemDatabase": true, "isReadOnly": false },
    { "name": "model", "isSystemDatabase": true, "isReadOnly": true },
    { "name": "appdb", "isSystemDatabase": false, "isReadOnly": false }
  ]
}
```

---

### GET `/api/v1/health`

Basic health and triage summary. **No authentication required.**

**Response (200):**

```json
{
  "status": "healthy",
  "timestamp": "2026-04-06T12:45:00Z",
  "version": "2.3.1",
  "activeConnections": 12,
  "activeSessions": 9,
  "totalDatabases": 5,
  "databasesOnline": 5,
  "errorRatePercent": 1.25,
  "lastFailureCode": "none",
  "uptime": "3.08:45:12",
  "checks": {
    "databases": "healthy",
    "request_errors": "healthy",
    "request_activity": "healthy",
    "memory": "healthy"
  }
}
```

---

### GET `/api/v1/health/detailed`

Detailed server diagnostics. **No authentication required.**

**Response (200):**

```json
{
  "status": "healthy",
  "timestamp": "2026-04-06T12:45:00Z",
  "version": "2.3.1",
  "uptimeSeconds": 284712,
  "activeSessions": 9,
  "activeConnections": 12,
  "memoryUsageMb": 128,
  "hostedDatabases": 5,
  "databasesOnline": 5,
  "databaseErrors": [],
  "errorRatePercent": 1.25,
  "totalRequests": 240,
  "failedRequests": 3,
  "averageRequestLatencyMs": 4.22,
  "lastFailureCode": "none",
  "lastFailureTimestamp": null,
  "checks": {
    "databases": "healthy",
    "request_errors": "healthy",
    "request_activity": "healthy",
    "memory": "healthy"
  },
  "protocols": {
    "grpc": { "activeConnections": 0, "totalConnections": 0, "totalRequests": 210, "failedRequests": 2, "totalMessages": 0, "errorMessages": 0 },
    "rest": { "activeConnections": 0, "totalConnections": 0, "totalRequests": 24, "failedRequests": 1, "totalMessages": 0, "errorMessages": 0 },
    "binary": { "activeConnections": 2, "totalConnections": 8, "totalRequests": 6, "failedRequests": 0, "totalMessages": 94, "errorMessages": 0 }
  },
  "garbageCollections": {
    "heapSizeMb": 64,
    "totalMemoryBytes": 67108864
  }
}
```

---

### GET `/api/v1/metrics`

Server metrics for monitoring systems.

**Response (200):**

```json
{
  "timestamp": "2026-04-06T12:45:00Z",
  "queriesPerSecond": 1,
  "activeConnections": 12,
  "activeSessions": 9,
  "totalConnections": 8,
  "totalRequests": 240,
  "failedRequests": 3,
  "errorRatePercent": 1.25,
  "averageLatencyMs": 4.22,
  "queryRequests": 180,
  "nonQueryRequests": 60,
  "totalRowsReturned": 12450,
  "totalBytesReceived": 524288,
  "totalBytesSent": 1782579,
  "lastFailureCode": "none",
  "lastFailureTimestamp": null,
  "memoryUsageMb": 128.5,
  "cpuUsagePercent": 0,
  "protocolMetrics": {
    "grpc": { "activeConnections": 0, "totalConnections": 0, "totalRequests": 210, "failedRequests": 2, "totalMessages": 0, "errorMessages": 0 },
    "rest": { "activeConnections": 0, "totalConnections": 0, "totalRequests": 24, "failedRequests": 1, "totalMessages": 0, "errorMessages": 0 },
    "binary": { "activeConnections": 2, "totalConnections": 8, "totalRequests": 6, "failedRequests": 0, "totalMessages": 94, "errorMessages": 0 }
  },
  "databaseMetrics": {
    "master": { "name": "master", "sizeMb": 0, "connectionCount": 0 },
    "appdb": { "name": "appdb", "sizeMb": 0, "connectionCount": 0 }
  }
}
```

---

## Error Responses

All error responses follow the same format:

```json
{
  "error": "Human-readable error message",
  "code": "ERROR_CODE",
  "details": "Additional context (optional)"
}
```

### Error Codes

| Code | HTTP Status | Description |
|------|-------------|-------------|
| `DATABASE_NOT_FOUND` | 400 | Specified database does not exist |
| `EMPTY_BATCH` | 400 | Batch request has no statements |
| `QUERY_ERROR` | 500 | SQL query execution failed |
| `EXECUTE_ERROR` | 500 | SQL statement execution failed |
| `BATCH_ERROR` | 500 | Batch execution failed |
| `SCHEMA_ERROR` | 500 | Schema retrieval failed |

### HTTP Status Codes

| Status | Meaning |
|--------|---------|
| 200 | Success |
| 400 | Bad request (invalid input) |
| 401 | Unauthorized (missing/invalid JWT) |
| 429 | Too Many Requests (rate limited) |
| 500 | Server error |

---

## curl Examples

```bash
# Health check (no auth)
curl -fsk https://localhost:8443/api/v1/health

# List databases
curl -fsk https://localhost:8443/api/v1/databases \
  -H "Authorization: Bearer $TOKEN"

# Create table
curl -fsk -X POST https://localhost:8443/api/v1/execute \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"sql": "CREATE TABLE products (id INTEGER, name TEXT, price REAL)", "database": "appdb"}'

# Insert data
curl -fsk -X POST https://localhost:8443/api/v1/execute \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"sql": "INSERT INTO products VALUES (1, '\''Laptop'\'', 999.99)", "database": "appdb"}'

# Query
curl -fsk -X POST https://localhost:8443/api/v1/query \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"sql": "SELECT * FROM products", "database": "appdb"}'

# Schema
curl -fsk "https://localhost:8443/api/v1/schema?database=appdb" \
  -H "Authorization: Bearer $TOKEN"
```
---

## Management: live activity (issue #573)

### GET `/api/v1/management/activity` — administrator only

What the server is executing **right now**: the queries in flight and the sessions that were refused a transaction
because another session holds the database's storage transaction. The payload names sessions, users and a SQL preview,
which is why it is `admin` only.

```json
{
  "timestamp": "2026-12-06T08:15:00Z",
  "activeSessionCount": 3,
  "activeQueries": [
    {
      "sessionId": "s-1",
      "database": "appdb",
      "user": "alice",
      "sqlPreview": "SELECT * FROM orders WHERE total > 100",
      "startedUtc": "2026-12-06T08:14:59Z",
      "elapsedMs": 812.4
    }
  ],
  "transactionConflicts": [
    { "sessionId": "s-2", "database": "appdb", "user": "bob", "blockedBySession": "s-1", "atUtc": "2026-12-06T08:14:58Z" }
  ]
}
```

- `activeQueries` is **live**: an entry exists only while the call is executing (recorded around the engine call, removed
  when it returns), so an idle server returns an empty list.
- `sqlPreview` is truncated to 160 characters and flattened to one line — never the whole statement.
- `transactionConflicts` records a write that waited on another open transaction in `SingleWriter` mode until the
  per-database gate timed out (10 s → `TransactionBusy` / SQLSTATE `55P03`); in `MultiWriter` mode a concurrent
  same-row write fails immediately with an MVCC conflict (`MvccWriteConflictException` / `40001`). The list keeps the
  last 50 conflicts, in memory only — a durable trail is the audit stream (#576).
- `blockedBySession` is filled only when the holder can be identified; it is empty rather than guessed.
- Covered by `ManagementActivityTests`. There is **no gRPC counterpart yet**; every RPC that exists is listed in
  [`GRPC_CAPABILITY_MATRIX.md`](GRPC_CAPABILITY_MATRIX.md).

### POST `/api/v1/backup/start?database=appdb[&kind=full|differential|incremental][&baseId=<id>]` — administrator only (issues #572, #612)

Takes a backup of a hosted database. The engine flushes its WAL and metadata first, then:

| `kind` | What is stored | `baseId` |
|---|---|---|
| `full` (default) | the whole database path, under `<database root>/backups/<utc>-full-<random>/` | ignored |
| `differential` | the blocks that changed since a **full** backup, as a delta directory | **required** — the full backup's id |
| `incremental` | the blocks that changed since the **previous backup of any kind** | optional — defaults to the newest backup |

Every backup writes a `manifest.json` next to its payload, and a delta records the backup it descends from in `baseId`:

```json
{
  "id": "20261206T081500123Z-full-3f9a1c7d",
  "database": "appdb",
  "kind": "full",
  "createdUtc": "2026-12-06T08:15:00.123Z",
  "sizeBytes": 14733312,
  "path": "C:/data/appdb/backups/20261206T081500123Z-full-3f9a1c7d/appdb",
  "baseId": null
}
```

An incremental of that full reports `"kind": "incremental"`, `"baseId": "20261206T081500123Z-full-3f9a1c7d"` and a `path`
that is the delta directory.

- `path` is the copied database — a directory for directory storage, a single `.scdb` file for single-file storage; for
  a delta it is the directory holding `files.json` + the delta tree (directory mode) or `database.delta` (single file).
  The id is generated (the database name is not part of the path: it comes from a request) and each backup records its
  database in the manifest.
- An unknown database is `400 DATABASE_NOT_FOUND`; an unknown `kind`, or a `differential` without `baseId`, is
  `400 INVALID_ARGUMENTS`; a delta with no base yet (no backup has been taken) or a base that is not a full for a
  differential is `400 BACKUP_INVALID_STATE`; a copy failure is `500 BACKUP_ERROR` with the message.
- Nothing here writes into the storage format. Scheduling and retention are configuration-driven (`Server:Backups`), and
  retention keeps every backup a retained one descends from, so a kept delta is always restorable. Restore is
  `POST /api/v1/backup/restore` (below).

### GET `/api/v1/backup/list?database=appdb` — administrator only (issue #572)

Lists the backups that have a readable manifest, newest first; without `?database=` it walks every hosted database.
A half-written or hand-edited manifest is skipped rather than guessed at. `baseId` on an entry is the backup it
descends from, so a client can draw the chain. Covered by `DatabaseBackupServiceTests` and
`DatabaseBackupIncrementalTests`.

### POST `/api/v1/backup/restore?database=appdb&backupId=<id>` — administrator only (issue #572)

Restores a backup **over** the hosted database: flush, copy the current database aside, unregister it, replace it with
the backup and reopen it with the original settings to validate; the pre-restore copy is put back if any step fails.
A `differential` or `incremental` is reconstructed first — walking `baseId` up to its full and applying each delta in
order — and the reconstruction is restored like a full. `backupId` is one of the ids from `backup/list`. Returns
`DatabaseRestoreInfo` (`database`, `backupId`, `restoredPath`, `bytesRestored`, `validated`, `rolledBack`). A missing
argument is `400 INVALID_ARGUMENTS`; an unknown database or backup id is `400 RESTORE_REJECTED`; a failed restore is
`500 RESTORE_ERROR`.



---

**See Also:** [Quick Start](QUICKSTART.md) · [Client Guide](CLIENT_GUIDE.md) · [Security Guide](SECURITY.md)
