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

List all hosted databases.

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
- `transactionConflicts` is this engine's only "lock wait": one storage transaction per database (#560), so a second
  `BeginTransaction` is **refused** rather than queued. The list keeps the last 50 refusals, in memory only — a durable
  trail is the audit stream (#576).
- `blockedBySession` is filled only when the holder can be identified; it is empty rather than guessed.
- Covered by `ManagementActivityTests`. There is **no gRPC counterpart yet**; every RPC that exists is listed in
  [`GRPC_CAPABILITY_MATRIX.md`](GRPC_CAPABILITY_MATRIX.md).

### POST `/api/v1/backup/start?database=appdb` — administrator only (issue #572)

Takes a **full** backup of a hosted database: the engine flushes its WAL and metadata, the database path is copied to
`<database root>/backups/<utc>-full-<random>/`, and a `manifest.json` is written next to it.

```json
{
  "id": "20261206T081500123Z-full-3f9a1c7d",
  "database": "appdb",
  "kind": "full",
  "createdUtc": "2026-12-06T08:15:00.123Z",
  "sizeBytes": 14733312,
  "path": "C:/data/appdb/backups/20261206T081500123Z-full-3f9a1c7d/appdb"
}
```

- `path` is the copied database — a directory for directory storage, a single `.scdb` file for single-file storage. The id is generated (the database name is not part of the path: it comes from a request) and each backup records its database in the manifest.
- An unknown database is `400 DATABASE_NOT_FOUND`; a copy failure is `500 BACKUP_ERROR` with the message.
- **Only `full` exists.** Scheduling, retention and incremental/differential backups are not implemented (issue #572
  stays open), and nothing here writes into the storage format. Restore is `POST /api/v1/backup/restore` (below).

### GET `/api/v1/backup/list?database=appdb` — administrator only (issue #572)

Lists the backups that have a readable manifest, newest first; without `?database=` it walks every hosted database.
A half-written or hand-edited manifest is skipped rather than guessed at. Covered by `DatabaseBackupServiceTests`.

### POST `/api/v1/backup/restore?database=appdb&backupId=<id>` — administrator only (issue #572)

Restores a full backup **over** the hosted database: flush, copy the current database aside, unregister it, copy the
backup over it and reopen it with the original settings to validate; the pre-restore copy is put back if any step fails.
`backupId` is one of the ids from `backup/list`.

```json
{
  "database": "appdb",
  "backupId": "20261206T081500123Z-full-3f9a1c7d",
  "restoredPath": "C:/data/appdb/appdb",
  "bytesRestored": 40960,
  "validated": true,
  "rolledBack": false
}
```

- A missing `database`/`backupId` is `400 INVALID_ARGUMENTS`; an unknown database is `400 DATABASE_NOT_FOUND`; an unknown
  backup id (or a failed reopen) is `500 RESTORE_ERROR` with the message, and the pre-restore state is put back.



---

**See Also:** [Quick Start](QUICKSTART.md) · [Client Guide](CLIENT_GUIDE.md) · [Security Guide](SECURITY.md)
