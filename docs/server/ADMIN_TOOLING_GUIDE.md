# SharpCoreDB Admin Tooling & Adoption Guide (v2.3.22)

**Version:** v2.3.22  
**Audience:** DBAs, developers, DevOps engineers, enterprise evaluators  
**Last updated:** 2026

---

## Overview

This guide covers everything you need to connect external database tools to SharpCoreDB, run admin operations, monitor the server, and migrate from custom tooling to standard SQL clients.

SharpCoreDB exposes three connectivity endpoints:

| Endpoint | Protocol | Default Port | Best for |
|---|---|---|---|
| **Binary protocol** | PostgreSQL wire (TLS) | 5433 | All PostgreSQL-compatible tools |
| **gRPC API** | gRPC / HTTP2 (TLS) | 5001 | Native .NET clients, high-throughput apps |
| **HTTPS REST API** | HTTP/2 + JSON (TLS) | 8443 | Scripting, CI/CD, monitoring, management UI (SCDMS) |

---

## Tool Compatibility Matrix

Tested against SharpCoreDB v1.7.0 binary protocol (port 5433).

### GUI Tools

| Tool | Version Tested | Connect | Browse | Query | Export | Import | Notes |
|---|---|---|---|---|---|---|---|
| **DBeaver Community** | 24.x | ✅ | ✅ | ✅ | ✅ | ⚠️ | Use PostgreSQL driver. Large object import requires workaround. |
| **DBeaver PRO** | 24.x | ✅ | ✅ | ✅ | ✅ | ✅ | Full import/export via PostgreSQL COPY. |
| **Beekeeper Studio** | 4.x | ✅ | ✅ | ✅ | ✅ | ✅ | Select PostgreSQL connection type. |
| **DataGrip** | 2024.x | ✅ | ✅ | ✅ | ✅ | ⚠️ | Requires PostgreSQL 15+ compatibility mode. Some DDL introspection warnings. |
| **pgAdmin 4** | 8.x | ✅ | ✅ | ✅ | ⚠️ | ⚠️ | Use "PostgreSQL" server type. `pg_dump` not supported. |
| **TablePlus** | 5.x | ✅ | ✅ | ✅ | ✅ | ⚠️ | PostgreSQL connection. CSV import works; native import does not. |
| **HeidiSQL** | 12.x | ⚠️ | ⚠️ | ✅ | ⚠️ | ❌ | Connection works; some metadata queries fail. Query execution is stable. |
| **Azure Data Studio** | 1.x | ⚠️ | ❌ | ✅ | ❌ | ❌ | Requires PostgreSQL extension. DDL browsing not fully supported. |

### CLI Tools

| Tool | Version | Status | Notes |
|---|---|---|---|
| **psql** | 14+ | ✅ | Full query and admin support. Use `--sslmode=require`. |
| **pgcli** | 4.x | ✅ | Auto-complete works. Some `\d` meta-commands may return partial results. |
| **pg_dump** | 14+ | ⚠️ | Partial — structure dump works; custom data types may not round-trip. |
| **pg_restore** | 14+ | ⚠️ | Partial — standard table restores work. |

### BI / Analytics

| Tool | Status | Notes |
|---|---|---|
| **Power BI Desktop** | ✅ via ODBC | Use psqlODBC DSN. DirectQuery and Import modes supported. |
| **Tableau Desktop** | ✅ via ODBC | Use "Other Databases (ODBC)" connection with psqlODBC. |
| **Excel (Power Query)** | ✅ via ODBC | Add psqlODBC DSN; use "From ODBC" in Power Query. |
| **Apache Spark** | ✅ via JDBC | Use pgjdbc driver (`org.postgresql:postgresql:42.7.x`). |
| **Metabase** | ✅ | Use PostgreSQL database type, port 5433. |
| **Grafana** | ✅ | Use PostgreSQL data source plugin. |

### Programmatic

| Driver / Library | Language | Status | Notes |
|---|---|---|---|
| **SharpCoreDB.Client** | C# / .NET 11 | ✅ Native | Primary recommended driver. gRPC + ADO.NET. |
| **Npgsql** | C# / .NET | ✅ | Use via binary protocol. All standard operations work. |
| **psycopg2** | Python | ✅ | `sslmode='require'`, port 5433. |
| **psycopg3** | Python | ✅ | Recommended for async Python. |
| **pg8000** | Python | ✅ | Pure Python, no binary dependencies. |
| **asyncpg** | Python | ✅ | High-performance async Python client. |
| **pgjdbc** | Java | ✅ | Standard JDBC; add `ssl=true&sslmode=require`. |
| **node-postgres (pg)** | JavaScript/Node | ✅ | `ssl: { rejectUnauthorized: false }` for dev certs. |
| **go-pq / pgx** | Go | ✅ | `sslmode=require` in connection string. |

---

## Setup Flows

### Flow 1 — DBeaver (recommended for teams)

1. **Install DBeaver Community** from [dbeaver.io](https://dbeaver.io/download/).
2. **New Connection** → Select **PostgreSQL**.
3. Fill in:
   - Host: `your-server`
   - Port: `5433`
   - Database: `appdb`
   - Username / Password: as configured in `appsettings.json`
4. **Connection settings → SSL tab**:
   - SSL: Enabled
   - SSL mode: `require`
   - For dev/self-signed certs: disable certificate verification.
5. Click **Test Connection** → should return "Connected".
6. Browse schemas, tables, and run SQL in the SQL editor.

> **Tip:** DBeaver caches metadata. If you add tables in another session, right-click the schema → Refresh.

---

### Flow 2 — psql (CLI)

```bash
# Basic connection
psql "host=your-server port=5433 dbname=appdb user=admin sslmode=require"

# With password prompt
PGPASSWORD=yourpassword psql -h your-server -p 5433 -U admin -d appdb

# Verify metadata
\dt             -- list tables
\d tablename    -- describe table
SELECT version();
SELECT * FROM information_schema.tables LIMIT 10;
```

---

### Flow 3 — Npgsql (.NET)

```csharp
using Npgsql;

var connStr = "Host=your-server;Port=5433;Database=appdb;Username=admin;Password=secret;SSL Mode=Require;Trust Server Certificate=true";
await using var conn = new NpgsqlConnection(connStr);
await conn.OpenAsync();

await using var cmd = new NpgsqlCommand("SELECT id, name FROM users LIMIT 10", conn);
await using var reader = await cmd.ExecuteReaderAsync();
while (await reader.ReadAsync())
{
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
}
```

---

### Flow 4 — Python (psycopg2)

```python
import psycopg2

conn = psycopg2.connect(
    host="your-server",
    port=5433,
    dbname="appdb",
    user="admin",
    password="secret",
    sslmode="require"
)
cur = conn.cursor()
cur.execute("SELECT id, name FROM users LIMIT 10")
for row in cur.fetchall():
    print(row)
cur.close()
conn.close()
```

---

### Flow 5 — Power BI Desktop (via ODBC)

1. Install [psqlODBC 64-bit](https://www.postgresql.org/ftp/odbc/versions/msi/).
2. Open **ODBC Data Sources (64-bit)** → Add **System DSN** → select **PostgreSQL Unicode(x64)**.
3. Configure: Server = `your-server`, Port = `5433`, Database = `appdb`, SSL Mode = `require`.
4. In Power BI: **Get Data → ODBC** → select your DSN → authenticate → load tables.

---

### Flow 6 — Management UI (SCDMS)

The built-in Razor Pages web admin (`/admin`, `EnableWebAdmin` / `WebAdminPath`) has been **removed** from
`SharpCoreDB.Server` — the server is an API-only host now. The management UI lives in its own repository:

**→ [github.com/MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)**

1. Install / run SCDMS (see its README) and point it at the server's gRPC endpoint (`https://your-server:5001`)
   or the PostgreSQL wire port (5433).
2. The former pages — **Dashboard** (health, uptime), **Databases**, **Query** (500-row cap) and **Metrics** —
   are all part of SCDMS; it talks to the server over gRPC (`DatabaseService`), the REST API and the wire
   protocols.
3. Scripted administration that used the web admin can call the REST API (`/api/v1/...`) or the gRPC surface
   directly; both stay in this repository.

> There is no UI code left in this repository. `src/SharpCoreDB.Server/WebAdmin/README.md` points to SCDMS;
> `docs/SCDMS.md` documents the contract SCDMS consumes.

---

## Known Limitations & Mitigations

| Limitation | Affected Tools | Mitigation |
|---|---|---|
| `pg_dump` generates warnings for unsupported catalog entries | pg_dump, pgAdmin | Use SharpCoreDB's built-in export (Diagnostics → Export Snapshot) for full fidelity backups. |
| `LISTEN/NOTIFY` not supported | pgAdmin (notifications), Debezium | Use SharpCoreDB Event Sourcing package for change notification. |
| Large object API (`lo_*` functions) | Tools that use LOBs | Store binary data as `BLOB` columns; use file-system or object store for large files. |
| Scrollable/updatable cursors | Some BI tools (Tableau live queries) | Use Import mode instead of Live Query in BI tools that require scrollable cursors. |
| Some `pg_catalog` views return fewer columns | DataGrip, pgAdmin DDL editor | Minor cosmetic warnings; queries execute correctly. Tracked for v1.7.0 catalog expansion. |
| `pg_dump` schema-only mode may miss custom types | pg_dump `--schema-only` | Run `SHOW CREATE TABLE` in SCDMS (the management UI, github.com/MPCoreDeveloper/SCDMS) for accurate DDL. |
| HeidiSQL metadata queries may time out | HeidiSQL | Increase HeidiSQL "Net read timeout" to 30s in connection settings. |
| Case-sensitive identifiers | Tools sending double-quoted names | SharpCoreDB is case-insensitive for unquoted identifiers; double-quoted names are case-sensitive. |

---

## Diagnostics & Monitoring Quickstart

### Health Check Endpoint

```bash
curl -fsk https://your-server:8443/api/v1/health
# Response: {"status":"healthy","version": "2.3.1","uptime":"...","databases":[...]}
```

Integrate into monitoring systems (Prometheus blackbox exporter, Grafana, Datadog HTTP check):

```yaml
# Prometheus blackbox scrape example
- job_name: sharpcoredb_health
  metrics_path: /probe
  params:
    module: [http_2xx]
  static_configs:
    - targets: ['https://your-server:8443/api/v1/health']
```

### Metrics Endpoint

```bash
curl -fsk -H "Authorization: Bearer $TOKEN" https://your-server:8443/api/v1/metrics
```

Key metrics available:

| Metric | Description |
|---|---|
| `active_connections` | Current open connections |
| `total_queries` | Queries executed since startup |
| `query_latency_p50_ms` | Median query latency |
| `query_latency_p99_ms` | 99th percentile query latency |
| `bytes_read` / `bytes_written` | I/O totals |
| `protocol_grpc_requests` | gRPC request count |
| `protocol_binary_requests` | Binary protocol request count |
| `protocol_https_requests` | HTTP REST request count |

### Management UI (SCDMS)

The graphical management UI (formerly **SharpCoreDB.Viewer** / **SharpCoreDB.WebViewer**) has moved
to the standalone repo **[MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)**.
Diagnostics, database optimization (Optimize / Checkpoint WAL) and snapshot export live there.

The embedded Razor Pages web admin (`src/SharpCoreDB.Server/WebAdmin`, `/admin` on the HTTPS API port) was
removed from the server as well — `SharpCoreDB.Server` is API-only (gRPC, REST, wire protocols). The folder
keeps a pointer in [`src/SharpCoreDB.Server/WebAdmin/README.md`](../../src/SharpCoreDB.Server/WebAdmin/README.md);
the `EnableWebAdmin` / `WebAdminPath` configuration keys no longer exist.

---

## Migration: From Custom Tooling to Standard SQL Clients

### If you used raw SharpCoreDB.Client (embedded mode)

Your embedded `SharpCoreDB` object becomes a `SharpCoreDBConnection` connecting to the server:

```csharp
// Before (embedded)
using var db = new SharpCoreDatabase("./data/app.scdb");
var results = db.ExecuteSQL("SELECT * FROM users");

// After (server mode, Npgsql)
await using var conn = new NpgsqlConnection("Host=localhost;Port=5433;Database=appdb;...");
await conn.OpenAsync();
await using var cmd = new NpgsqlCommand("SELECT * FROM users", conn);
await using var reader = await cmd.ExecuteReaderAsync();
```

### If you used the custom HTTP/gRPC client

The REST API format is unchanged. JWT auth token flow is the same. Only the connection endpoint changes:

```bash
# Before: direct localhost embedded API
curl http://localhost:5000/api/query ...

# After: HTTPS server API
curl -fsk https://your-server:8443/api/v1/query -H "Authorization: Bearer $TOKEN" ...
```

### If you used custom SQL scripts against a file database

1. Start the SharpCoreDB server, pointing to your existing `.scdb` file.
2. Connect with psql or DBeaver using the binary protocol.
3. Run your existing SQL — the SQL dialect is unchanged.
4. Use `COPY` or `INSERT ... SELECT` to migrate data between databases.

---

## Connection String Reference

### SharpCoreDB.Client (native .NET)

```
Server=localhost;Port=5001;Database=appdb;Username=admin;Password=secret;SSL=true;PreferHttp3=false
```

### Npgsql / PostgreSQL wire protocol

```
Host=localhost;Port=5433;Database=appdb;Username=admin;Password=secret;SSL Mode=Require;Trust Server Certificate=true
```

### psql CLI

```
postgresql://admin:secret@localhost:5433/appdb?sslmode=require
```

### pgjdbc (Java)

```
jdbc:postgresql://localhost:5433/appdb?user=admin&password=secret&ssl=true&sslmode=require
```

### psycopg2 (Python)

```
host=localhost port=5433 dbname=appdb user=admin password=secret sslmode=require
```

### ODBC (DSN-less)

```
Driver={PostgreSQL Unicode(x64)};Server=localhost;Port=5433;Database=appdb;Uid=admin;Pwd=secret;SSLmode=require;
```

---

## Support Matrix by Version

| SharpCoreDB Version | Binary Protocol | REST API | Web Admin (removed — use SCDMS) | Min psqlODBC | Min pgjdbc |
|---|---|---|---|---|---|
| v1.7.0 | ✅ v3 full | ✅ v1 | ✅ optional | 13.02 | 42.7 |
| v1.5.x | ✅ v3 partial | ✅ v1 | ❌ | 13.02 | 42.7 |
| v1.4.x | ⚠️ v3 minimal | ✅ v1 | ❌ | Not certified | Not certified |

---

*This guide is version-aligned to SharpCoreDB v1.7.0. For older versions, consult the archived docs.*
