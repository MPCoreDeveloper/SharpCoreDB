# SharpCoreDB Binary Protocol Specification (v2.3.23)

**Protocol Version:** 1.0  
**Compatible With:** PostgreSQL Wire Protocol (extended)  
**Transport:** TCP/IP with TLS 1.2+  
**Default Port:** 5433  

---

## Overview

The SharpCoreDB binary protocol provides PostgreSQL-compatible wire protocol support for high-performance database access. It extends the PostgreSQL protocol with SharpCoreDB-specific features like vector search and graph operations.

### Key Features
- **PostgreSQL Compatible:** Works with existing PostgreSQL clients and drivers
- **High Performance:** Binary serialization, streaming results
- **Secure:** TLS-only, no plain text connections; clients authenticate with SCRAM-SHA-256 over TLS. The legacy cleartext password challenge inside TLS is available only when `AllowCleartextPasswordFallback` is explicitly enabled
- **Extensible:** Custom message types for SharpCoreDB features

---

## Message Format

All messages follow the PostgreSQL wire protocol format:

```
┌─────────┬─────────┬──────────────────────┐
│ Type    │ Length  │ Payload              │
│ (1 byte)│ (4 byte)│ (Length - 4 bytes)   │
└─────────┴─────────┴──────────────────────┘
```

- **Type:** ASCII character identifying message type
- **Length:** Total message length in bytes (including length field)
- **Payload:** Message-specific data

---

## Connection Lifecycle

### 1. Startup Message (Client → Server)

```
Type: (no type byte, starts with length)
Length: 4 bytes (total message length)
Protocol Version: 4 bytes (196608 = 3.0)
Parameters: null-terminated key=value pairs
  - user: username
  - database: database name
  - client_encoding: UTF8
  - application_name: client name
  - sharpcoredb_version: client version
```

**Example:**
```
00 00 00 4F 00 03 00 00 75 73 65 72 00 61 64 6D 69 6E 00
64 61 74 61 62 61 73 65 00 6D 79 64 62 00 63 6C 69 65 6E
74 5F 65 6E 63 6F 64 69 6E 67 00 55 54 46 38 00 61 70 70
6C 69 63 61 74 69 6F 6E 5F 6E 61 6D 65 00 53 68 61 72 70
43 6F 72 65 44 42 20 43 6C 69 65 6E 74 00 73 68 61 72 70
63 6F 72 65 64 62 5F 76 65 72 73 69 6F 6E 00 31 2E 35 2E
30 00 00
```

### 2. Authentication Request (Server → Client)

```
Type: 'R'
Length: 4 bytes
Auth Type: 4 bytes
  - 0: AuthenticationOk
  - 3: AuthenticationCleartextPassword (legacy fallback only; requires explicit configuration)
  - 10: AuthenticationSASL
  - 11: AuthenticationSASLContinue
  - 12: AuthenticationSASLFinal
```

### 3. SCRAM-SHA-256 Authentication (Server and Client)

SCRAM-SHA-256 (RFC 5802 / RFC 7677) is the default and preferred authentication method. The exchange runs
only after the TLS upgrade and uses the PostgreSQL SASL message format:

1. Server → Client: `AuthenticationSASL` (`R`, auth type `10`) offering the single mechanism
   `SCRAM-SHA-256\0\0`.
2. Client → Server: `SASLInitialResponse` (`p`):

```
Mechanism: "SCRAM-SHA-256" + NUL
Initial response length: 4-byte big-endian integer
Initial response: "n,,n=<escaped-user>,r=<client-nonce>"
```

3. Server → Client: `AuthenticationSASLContinue` (`R`, auth type `11`) with the server-first message
   `r=<client-nonce><server-nonce>,s=<salt-base64>,i=<iterations>`.
4. Client → Server: `SASLResponse` (`p`) with the client-final message
   `c=biws,r=<combined-nonce>,p=<client-proof-base64>`.
5. Server → Client: `AuthenticationSASLFinal` (`R`, auth type `12`) with `v=<server-signature-base64>`,
   followed by `AuthenticationOk` (`R`, auth type `0`) once the session is created.

Failed credentials (unknown user, wrong password/proof, locked-out account) return `FATAL 28P01` after the
same-sized dummy exchange for unknown or legacy-only users, so account existence is not disclosed. Malformed,
oversized (over 4096 bytes) or unsupported-mechanism SASL messages return `FATAL 08P01` before allocation.
The server verifies configured `SCRAM-SHA-256$<iterations>:<salt>$<stored-key>:<server-key>` verifiers, or
derives the keys from a `pbkdf2-sha256$...` password hash. Legacy SHA-256 hex hashes cannot produce a SCRAM
verifier; enable `Security:AllowCleartextPasswordFallback` explicitly only during a migration window, and
migrate to PBKDF2 or an explicit SCRAM verifier to remove the downgrade.

### 4. Cleartext Password Fallback (Legacy Only, Client → Server)

Only when `Security:AllowCleartextPasswordFallback` is `true` and the startup user has no SCRAM verifier
(for example, a legacy SHA-256 hex account) does the server send `AuthenticationCleartextPassword` (`R`, auth
type `3`). Accounts with a `ScramVerifier` or a `pbkdf2-sha256` `PasswordHash` still use SCRAM-SHA-256 while the
migration switch is on. The client answers with a PostgreSQL `PasswordMessage` (`p`): a null-terminated password
string. The payload is bounded to 1024 bytes and the channel is still TLS; this mode is not used by default.

### 5. Authentication OK (Server → Client)

```
Type: 'R'
Length: 8 bytes
Auth Type: 0 (AuthenticationOk)
```

### 6. Parameter Status (Server → Client)

```
Type: 'S'
Length: 4 bytes
Parameter: null-terminated string (name)
Value: null-terminated string
```

**Common Parameters:**
- server_version: "2.3.1" (the running server version)
- client_encoding: "UTF8"
- server_encoding: "UTF8"
- session_authorization: username
- sharpcoredb_features: "vector,graph,analytics"

### 7. Backend Key Data (Server → Client)

```
Type: 'K'
Length: 12 bytes
Process ID: 4 bytes
Secret Key: 4 bytes
```

### 8. Ready For Query (Server → Client)

```
Type: 'Z'
Length: 5 bytes
Transaction Status: 1 byte
  - 'I': Idle (not in transaction)
  - 'T': In transaction
  - 'E': In failed transaction
```

---

## Query Execution

### 1. Query Message (Client → Server)

```
Type: 'Q'
Length: 4 bytes
Query: null-terminated SQL string
```

### 2. Row Description (Server → Client)

```
Type: 'T'
Length: 4 bytes
Field Count: 2 bytes
Field Data: repeated for each field
  - Field Name: null-terminated string
  - Table OID: 4 bytes (0 for computed columns)
  - Column OID: 4 bytes (0 for computed columns)
  - Data Type OID: 4 bytes (SharpCoreDB type mapping)
  - Data Type Size: 2 bytes (-1 for variable)
  - Type Modifier: 4 bytes
  - Format Code: 2 bytes (0=text, 1=binary)
```

**SharpCoreDB Type OIDs:**
- INTEGER: 23
- LONG: 20
- REAL: 701
- STRING: 25
- BLOB: 17
- BOOLEAN: 16
- DATETIME: 1114
- GUID: 2950
- ULID: 2951
- ROWREF: 2952 (SharpCoreDB extension)
- VECTOR: 2953 (SharpCoreDB extension)
- DECIMAL: 1700

### 3. Data Row (Server → Client)

```
Type: 'D'
Length: 4 bytes
Field Count: 2 bytes
Field Data: repeated for each field
  - Field Length: 4 bytes (-1 for NULL)
  - Field Value: variable length bytes
```

### 4. Command Complete (Server → Client)

```
Type: 'C'
Length: 4 bytes
Command Tag: null-terminated string
  - INSERT: "INSERT oid rows" (e.g., "INSERT 0 5")
  - UPDATE: "UPDATE rows" (e.g., "UPDATE 3")
  - DELETE: "DELETE rows" (e.g., "DELETE 2")
  - SELECT: "SELECT rows" (e.g., "SELECT 100")
```

### 5. Empty Query Response (Server → Client)

```
Type: 'I'
Length: 4 bytes
```

---

## Extended Query Protocol (Prepared Statements)

### 1. Parse Message (Client → Server)

```
Type: 'P'
Length: 4 bytes
Statement Name: null-terminated string
Query: null-terminated string
Parameter Type Count: 2 bytes
Parameter Type OIDs: 4 bytes each
```

### 2. Bind Message (Client → Server)

```
Type: 'B'
Length: 4 bytes
Portal Name: null-terminated string
Statement Name: null-terminated string
Parameter Format Count: 2 bytes
Parameter Formats: 2 bytes each (0=text, 1=binary)
Parameter Count: 2 bytes
Parameter Values: variable (length + data)
Result Format Count: 2 bytes
Result Formats: 2 bytes each (0=text, 1=binary)
```

### 3. Describe Message (Client → Server)

```
Type: 'D'
Length: 4 bytes
Describe Type: 1 byte ('S' for statement, 'P' for portal)
Name: null-terminated string
```

### 4. Execute Message (Client → Server)

```
Type: 'E'
Length: 4 bytes
Portal Name: null-terminated string
Max Rows: 4 bytes (0 = unlimited)
```

### 5. Sync Message (Client → Server)

```
Type: 'S'
Length: 4 bytes
```

### 6. Parse Complete (Server → Client)

```
Type: '1'
Length: 4 bytes
```

### 7. Bind Complete (Server → Client)

```
Type: '2'
Length: 4 bytes
```

### 8. Parameter Description (Server → Client)

```
Type: 't'
Length: 4 bytes
Parameter Count: 2 bytes
Parameter Type OIDs: 4 bytes each
```

---

## Transaction Management

### 1. Begin Transaction

```
Query: 'Q'
SQL: "BEGIN" or "START TRANSACTION [isolation level]"
```

### 2. Commit Transaction

```
Query: 'Q'
SQL: "COMMIT"
```

### 3. Rollback Transaction

```
Query: 'Q'
SQL: "ROLLBACK"
```

### 4. Savepoint

```
Query: 'Q'
SQL: "SAVEPOINT name" / "RELEASE SAVEPOINT name" / "ROLLBACK TO SAVEPOINT name"
```

Savepoints are refused (SQLSTATE 0A000).

### 5. Read-only transactions

`BEGIN READ ONLY`, `START TRANSACTION READ ONLY` and `SET TRANSACTION READ ONLY` hold the open transaction
read-only; `default_transaction_read_only = on` (by `SET`, `SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY` or
at connect with `options='-c default_transaction_read_only=on'`) holds every transaction that declares no mode. A
statement that writes, `SELECT … FOR UPDATE` included, is then refused with SQLSTATE 25006
(`cannot execute INSERT in a read-only transaction`).

---

## Session settings

`SET`, `SHOW`, `RESET` and `DISCARD` are answered by the endpoint, per connection:

- `SHOW name` answers one row in a column of that name; `SHOW ALL` lists every setting.
- A setting the server keeps but does not act on (`search_path`, `statement_timeout`, `application_name`,
  `extra_float_digits`, the planner's `enable_*` …) is stored and shown back. A name with a dot is a custom
  setting, as in PostgreSQL.
- A value the server cannot honour is refused with SQLSTATE 0A000: `standard_conforming_strings = off`, a
  `client_encoding` other than UTF8, a `TimeZone` other than UTC, a `DateStyle` that is not ISO. The server's own
  settings (`server_version`, `server_encoding`, `integer_datetimes` …) cannot be changed (55P02). An unknown name is
  42704.
- `SET LOCAL` lasts until the transaction ends; `DISCARD ALL` resets every setting and closes the connection's
  prepared statements, and is refused inside a transaction block (25001).
- A change to a reported setting (`application_name`, `client_encoding`, `DateStyle`, `TimeZone`,
  `default_transaction_read_only`, `standard_conforming_strings` …) is sent as ParameterStatus.

## Statements the endpoint reads before the engine

- `value::type` is `CAST(value AS type)`, for a literal, a parameter (`$1::int4`), a qualified name, a
  parenthesized expression or a function call, with type modifiers (`varchar(20)`), multi-word types
  (`double precision`, `timestamp with time zone`) and chains (`x::text::int`). A type the engine has no affinity for
  (`name`, `regclass`, `"char"`, `json`, an array such as `text[]`) is cast to text, and `oid` to an integer.
- `public` names the schema every table is in: `"public"."t"` and `public.t` are `t`.
- A row-locking clause (`FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`, `FOR KEY SHARE`, with `OF`, `NOWAIT` or
  `SKIP LOCKED`) on a **single-writer** database is removed with the issue #912 notice; in a transaction the statement
  runs as a write, which takes the database's single transaction gate — a stronger lock than a row lock. On a
  **multi-writer** database (`ConcurrencyMode.MultiWriter`, requirement R-CW) the clause is applied to the rows the
  statement selected: they are claimed for the session in the database's row-lock registry (`RowLockRegistry`),
  `SKIP LOCKED` leaves the rows another session holds out of the result, `NOWAIT` answers SQLSTATE 55P03, plain
  `FOR UPDATE` waits for the holder (the gate's timeout) and then answers 55P03; the locks end with the transaction
  (or with the statement, in autocommit) and no notice is sent, because nothing was dropped. Advisory locks are
  unaffected — they keep their own registry on either engine.
- `INSERT`, `UPDATE` and `DELETE` with `RETURNING` send their rows; Describe reads the columns from the table and
  does not run the write.
- `EXPLAIN [ ( FORMAT { TEXT | JSON } ) ] SELECT …` answers one `QUERY PLAN` column: a line per plan node, or one
  JSON document in PostgreSQL's plan shape (`Node Type`, `Relation Name`, `Filter`, `Sort Key`, `Plans`).
  `ANALYZE` and the YAML and XML formats are refused (0A000).
- The advisory-lock functions — `SELECT pg_advisory_xact_lock(key)`, `pg_try_advisory_xact_lock(key)`,
  `pg_advisory_lock(key)`, `pg_try_advisory_lock(key)` and `pg_advisory_unlock(key)` — are answered by the endpoint,
  before the database's transaction gate (issue #914): a lock that waits must not wait for another session's
  transaction, and taking one takes nothing from the gate. The key is one bigint or the `(int4, int4)` pair — two
  **separate key spaces** that never overlap: while `pg_advisory_lock(42)` is held, `pg_try_advisory_lock(0, 42)` is
  free and `pg_advisory_unlock(42)` answers `false` for the holder of `(0, 42)` (PostgreSQL 18.7) — and keys are per
  database. The key can be written as an integer literal, as a bound parameter (`$n`; one parameter for the bigint
  form, `$1, $2` for the pair) or as `hashtext(text)` / `hashtextextended(text, seed)` over a parameter or a string
  literal, evaluated with PostgreSQL's own lookup3 (`PgHash`), so `pg_advisory_xact_lock(hashtext($1))` names the key
  PostgreSQL names. The xact forms last until the transaction ends — `COMMIT`, `ROLLBACK`, or the statement's own
  implicit transaction — and the session forms until `pg_advisory_unlock` answers `true` or the connection closes;
  `pg_try_*` answers `true`/`false` at once, the blocking forms wait with the gate's timeout and answer SQLSTATE
  55P03 when the holder does not let go in time, and their result is void (a text column with an empty value). The
  shared forms — `pg_advisory_lock_shared`, `pg_try_advisory_lock_shared`, `pg_advisory_xact_lock_shared`,
  `pg_try_advisory_xact_lock_shared`, `pg_advisory_unlock_shared` — behave alike with shared holds (issue #920):
  shared holds of several sessions coexist, an exclusive hold excludes every other session's holds of either kind,
  each unlock form releases its own kind only, and `pg_advisory_unlock_all()` releases every session-scoped hold of
  the session (exclusive and shared) while leaving transaction-scoped holds until the transaction ends. Only the
  one-call `SELECT` is recognised; a parameter that was not bound answers 42P02, a key that is not an integer 22P02,
  a NULL key 22004 and a pair value outside int4 22003. Other expressions go to the engine.
- `LISTEN channel`, `UNLISTEN channel`, `UNLISTEN *`, `NOTIFY channel [, 'payload']` and
  `SELECT pg_notify('channel' [, 'payload'])` are answered by the endpoint, before the database's transaction gate,
  and the delivery reaches the listening session while it is idle (issue #915). A channel is an identifier — unquoted
  folds to lower case, quoted keeps its case — and a payload a single-quoted string literal (`''` is a quote) of at
  most PostgreSQL's 8000 bytes; a longer payload, or a channel name over 63 bytes, is refused with SQLSTATE 22023.
  A `NOTIFY` outside a transaction is delivered when the statement completes; inside one (explicit, or the implicit
  transaction of statements sent together) it is queued and delivered at `COMMIT`, and discarded by `ROLLBACK` or a
  failed transaction. The delivery is a `NotificationResponse` (`A`: the notifying session's pid — its backend key
  data value — the channel and the payload), written between the listener's responses and never inside one, so a
  session that only `LISTEN`s receives it without polling; sessions of another hosted database never receive it.
  `LISTEN` and `UNLISTEN` take effect at once (PostgreSQL defers them to the commit), and `pg_notify` answers one void
  text column with the `SELECT 1` tag. Only the one-call `SELECT` form is recognised; parameters and expressions go to
  the engine.
- `CREATE POLICY name ON table USING (column = current_tenant())` (or `current_setting('app.tenant')`), an optional
  `WITH CHECK` of the same shape, `DROP POLICY [IF EXISTS] name ON table`, and
  `ALTER TABLE table ENABLE | DISABLE ROW LEVEL SECURITY` are answered by the endpoint (issue #916): they manage the
  table's discriminator-column row-level policy, which is stored in the master database's catalog and therefore
  survives a restart. One policy per table; a statement outside the supported shape, and a policy on a table or
  column that is not there, is refused with a clear SQLSTATE (`0A000` / `42P01` / `42703` / `42710` / `42704`), never
  accepted silently. The tenant a policy compares against is `SET app.tenant` when the connection set one, else the
  session's JWT tenant. See `docs/server/SECURITY.md`.

## Sequences in the catalog

The engine's sequences (`CREATE SEQUENCE`, read through `IMetadataProvider.GetSequences()`) are answered as
PostgreSQL reports them, so a tool that lists sequences finds them:

- `pg_class`: one row per sequence, `relkind = 'S'`, `relname` the name without its schema, `relnamespace` the OID of
  its schema's `pg_namespace` row, `relnatts = 3`, `reltuples = 1`. The OID is stable: it is derived from the name.
- `pg_namespace` lists `public`, `pg_catalog`, `information_schema`, then every schema the database reports and every
  schema a sequence names (`CREATE SEQUENCE audit.s` without `CREATE SCHEMA audit` still has its row).
- `pg_sequence`: `seqrelid` (the `pg_class` OID), `seqtypid = 20` (`int8`), `seqstart`, `seqincrement`, `seqmin`,
  `seqmax`, `seqcache = 1`, `seqcycle = false`.
- `pg_sequences`: `schemaname`, `sequencename`, `sequenceowner`, `data_type = 'bigint'`, `start_value`, `min_value`,
  `max_value`, `increment_by`, `cycle`, `cache_size`, and `last_value` — NULL until the first `NEXT VALUE FOR`.
- The engine has no `MINVALUE`, `MAXVALUE`, `CACHE` or `CYCLE`: the bounds are PostgreSQL's defaults for the
  direction (1 to 9223372036854775807 ascending, -9223372036854775808 to -1 descending), widened to take in a start
  value outside them.
- Identity and serial columns are not backed by a sequence, so `pg_depend` has no ownership link for them and
  `pg_get_serial_sequence` answers NULL.
## Catalog queries

A query over `pg_catalog` or `information_schema`, and the session functions selected alone (`version()`,
`current_database()`, `current_schema()`, `current_user`), are answered by the endpoint's catalog, not the engine's
tables. Each result column is described and sent in the type PostgreSQL gives it, so a client reads it with a typed
getter (`GetBoolean`, `GetInt16`, `GetFieldValue<uint>` for an oid):

- A pg_catalog column has PostgreSQL's type: `pg_class.oid` and every other OID column `oid` (26), `relname` and the
  other identifiers `name` (19), `relnatts` and `attnum` `int2` (21), `relpages` `int4` (23), `reltuples` `float4`
  (700), `relhasindex`, `attnotnull`, `indisprimary` and the other flags `bool` (16), `relkind` and the other codes
  `"char"` (18), `indkey` `int2vector` (22), `proargtypes` `oidvector` (30), `conkey` `int2[]` (1005).
- An information_schema column has its domain's base type, which is what the wire carries for it: `sql_identifier`
  as `name` (19), `cardinal_number` (`ordinal_position`) as `int4` (23), `character_data` and `yes_or_no`
  (`is_nullable`) as `varchar` (1043), `time_stamp` as `timestamptz` (1184).
- A result column that is a column reference keeps its source column's type, plain, qualified, aliased, through a
  derived table or as a scalar subquery. An expression whose result type is known gets it: `count(*)` `int8`, a
  `CAST` or `::` its target type, a comparison, `NOT`, `EXISTS`, `has_*_privilege` and `pg_*_is_visible` `bool`, a
  `CASE` whose results share one type that type, `format_type`, `pg_get_*def`, `array_to_string` and `string_agg`
  `text`, `current_schema()` and `current_database()` `name`.
- Anything else, and a column PostgreSQL types as `regproc`, `aclitem[]`, `pg_node_tree` or `xid`, is `text` (25),
  as every catalog column was before.

The types depend on the query's SQL, not its rows, so Describe and Execute agree. A prepared statement is described
with every parameter NULL and its Executes send their rows in the types its Describe reported. Text results are
PostgreSQL's output forms (`t`/`f`, `1 2` for an int2vector, `{1,2}` for an array); binary results are its send
forms (an array or vector in array_send's layout). Npgsql's type loading is answered with every one of these types,
the arrays after the base types, so it decodes each column.

---

## SharpCoreDB Extensions

### Vector Search Extension

**Custom Query Format:**
```sql
SELECT * FROM vector_search('table_name', 'vector_column', '[1.0,2.0,3.0]', 10, 'cosine');
```

**Result Format:** Standard DataRow messages with vector distance as additional column.

### Graph Operations Extension

**Custom Query Format:**
```sql
SELECT * FROM graph_traverse('start_table', 123, 'relationship_column', 'OUTGOING', 3);
```

**Result Format:** Standard DataRow messages with path information.

### Analytics Extension

**Custom Query Format:**
```sql
SELECT percentile(column, 95) FROM table_name;
```

**Result Format:** Standard DataRow messages with computed analytics values.

---

## Error Handling

### Error Response (Server → Client)

```
Type: 'E'
Length: 4 bytes
Error Fields: repeated null-terminated strings
  - 'S': Severity ('ERROR', 'FATAL', 'PANIC', 'WARNING', 'NOTICE', 'DEBUG', 'INFO', 'LOG')
  - 'C': SQLSTATE code (5 characters)
  - 'M': Message
  - 'D': Detail
  - 'H': Hint
  - 'P': Position (character offset in query)
  - 'p': Internal position
  - 'q': Internal query
  - 'W': Where
  - 'F': File (source code file)
  - 'L': Line (source code line)
  - 'R': Routine (source code function)
```

**Common SQLSTATE Codes:**
- 08003: connection_does_not_exist
- 08006: connection_failure
- 23505: unique_violation
- 23503: foreign_key_violation
- 23502: not_null_violation
- 42703: undefined_column
- 42P01: undefined_table

### Notice Response (Server → Client)

```
Type: 'N'
Length: 4 bytes
Notice Fields: same format as Error Response
```

---

## Connection Termination

### 1. Terminate Message (Client → Server)

```
Type: 'X'
Length: 4 bytes
```

### 2. Connection Close (Server closes connection)

No message sent, connection is closed.

---

## Performance Optimizations

### 1. Binary Format
- Use binary format (format code = 1) for better performance
- Avoid text parsing overhead for numeric types

### 2. Streaming Results
- Server can send partial result sets
- Client can request more data with Execute messages

### 3. Connection Pooling
- Clients should maintain connection pools
- Avoid connection churn for better performance

### 4. Prepared Statements
- Use Parse/Bind/Execute for repeated queries
- Reduces parsing overhead

---

## Security Considerations

### 1. TLS Required
- All connections MUST use TLS 1.2 or higher
- No plain text connections allowed

### 2. Authentication
- Default method: SCRAM-SHA-256 (SASL, auth types 10/11/12) over TLS
- Server-side verifiers: postgres-style `SCRAM-SHA-256$<iterations>:<salt>$<stored-key>:<server-key>` or a derived `pbkdf2-sha256$...` user password hash
- Legacy SHA-256 hashes are refused on the SCRAM path unless `Security:AllowCleartextPasswordFallback` is explicitly enabled
- Failed credentials use the existing per-principal lockout/throttle and Binary protocol audit trail

### 3. Authorization
- Row-level security through SQL
- Column-level permissions via views

### 4. Audit Logging
- All queries are logged with session information
- Sensitive data is masked in logs

---

## Implementation Notes

### Client Libraries
- **.NET:** Use `Npgsql` with SharpCoreDB extensions
- **Python:** Use `psycopg2` or `asyncpg`
- **JavaScript:** Use `pg` library
- **Go:** Use `pq` driver

### Testing
- Use PostgreSQL test suites for protocol compliance
- SharpCoreDB-specific features require custom tests

### Monitoring
- Connection count and query statistics
- Protocol-level metrics for performance tuning

---

**Last Updated:** December 29, 2026  
**Protocol Version:** 1.0  
**Compatible Clients:** PostgreSQL-compatible drivers
