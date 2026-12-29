# Contract: PostgreSQL-Wire Authorization Boundary

**Feature**: `018-pgwire-rbac`  
**Status**: Design contract for implementation  
**Applies to**: PostgreSQL-wire simple-query and extended-protocol sessions on `SharpCoreDB.Server.Core`

## 1. Purpose

Every statement accepted by a PostgreSQL-wire session is authorized before it can read from, write to, lock rows in, mutate a sequence in, or administer a policy in a database. The session is already authenticated over TLS and is bound to one configured role, user, tenant, and database. Authorization never relies on SQL comments, string literals, client-supplied transaction modes, or a previous connection-time decision.

## 2. Error Contract

### 2.1 Authorization denial

For a statement/path that is denied by role, tenant/database scope, grant scope, or fail-closed classification:

- Backend message: PostgreSQL `ErrorResponse`.
- SQLSTATE: `42501` (`insufficient_privilege`).
- Message: a safe denial such as `permission denied for database "db"` or `permission denied for <operation>`; it must not disclose credentials, parameter values, or policy predicates.
- Timing: before the database executor, policy repository, catalog execution, row-lock registry, advisory-lock registry, or sequence function runs.
- Effect: no part of the denied statement executes; no data, schema, sequence value, row lock, advisory lock, or policy changes.

### 2.2 Existing errors keep their meaning

- Invalid authentication, TLS failure, missing database, and rate/quota failures keep their existing SQLSTATEs.
- A statement in an already-aborted transaction keeps `25P02` where the protocol currently emits it.
- An authorized Writer executing a write in an explicitly read-only transaction keeps `25006`.
- A Reader attempting a write in a read-only transaction receives `42501`, because role/scope authorization is evaluated before the transaction read-only check.
- Savepoints remain unsupported with the existing `0A000` behavior; no new savepoint behavior is introduced.

## 3. Role and Grant Contract

### 3.1 Inputs

A decision uses only server-controlled state:

- authenticated user name;
- configured `DatabaseRole` (Reader, Writer, Admin) established at authentication;
- session tenant identifier and database name;
- authenticated principal/claims retained for the connection;
- active database grants for that user, tenant, and database;
- statement capability produced by the classifier.

Client-provided SQL `SET`, transaction modes, comments, literal text, or `application_name` cannot change the role, user, tenant, or database.

### 3.2 Effective decision rule

The operation is allowed only when all applicable checks pass:

1. The statement classifies successfully; unknown/ambiguous state-changing statements require write/admin authority and fail closed when that authority is not proven.
2. The authenticated principal is present and the tenant/database scope allows the session database.
3. The configured role contains the required RBAC `Permission`; Admin-only operations require an Admin role.
4. If the principal has active database grants, at least one active grant for the session tenant/database includes the required `DatabasePermission` (or `Admin`). If the principal has no active grants, the role-governed path remains allowed.

The active-grant decision must evaluate the grant set and required permission consistently so a just-revoked grant cannot pass the check.

### 3.3 Startup / Connect

- After password/SCRAM authentication and database existence checks, CONNECT uses the same role, tenant scope, and opt-in grant rule.
- A grantless role-governed user is not rejected merely because the grant service is available; a grant-scoped user without a matching `Connect` grant is rejected with `42501`.
- A failed CONNECT returns no usable session.

## 4. Statement Capability Contract

The classifier and authorizer use a single mapping. A statement with multiple capabilities takes the union and the most restrictive authorization requirement.

| Capability | Examples | Role requirement | Database grant requirement | Side effect guarded |
|---|---|---|---|---|
| Read | `SELECT`, `VALUES`, `SHOW`, read-only catalog query | `Read`; `SchemaRead` for schema metadata | `Select` | none beyond reads |
| DML Insert | `INSERT`, `INSERT ... RETURNING` | `Write` | `Insert` | rows |
| DML Update | `UPDATE`, `UPDATE ... RETURNING` | `Write` | `Update` | rows |
| DML Delete | `DELETE`, `DELETE ... RETURNING` | `Write` | `Delete` | rows |
| Mixed DML | `MERGE`, data-modifying CTE | `Write` | relevant `Insert`/`Update`/`Delete` union | rows |
| DDL Create Table | `CREATE TABLE` | `SchemaModify` | `CreateTable` | schema |
| DDL Create Index | `CREATE INDEX` | `SchemaModify` | `CreateIndex` | schema |
| DDL Alter | `ALTER TABLE` / `ALTER ...` | `SchemaModify` | `Alter` | schema |
| DDL Drop/Truncate | `DROP ...`, `TRUNCATE` | `SchemaModify` | `Drop` | schema/rows |
| Row-locking read | `SELECT ... FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`, `FOR KEY SHARE`, including CTE/nested forms | `Write` | `Update` | row locks |
| Sequence mutation | `nextval(...)`, `setval(...)` in any executable expression, including `SELECT` and Describe | `Write` | `Execute` | sequence state |
| Policy administration | `CREATE POLICY`, `DROP POLICY`, `ALTER TABLE ... ENABLE/DISABLE ROW LEVEL SECURITY` | Admin role required | `Admin` | policy catalog + engine |
| Admin catalog/administrative surface | security/administration metadata or control surfaces classified as admin | Admin role required | `Admin` | administrative state |
| Transaction lifecycle | `BEGIN`, `START TRANSACTION`, `COMMIT`, `END`, `ROLLBACK`, `ABORT` | `Read` / session access | `Connect` | transaction status; never grants write authority |
| Session/local setting | read-only supported settings, `SET app.tenant` for RLS | `Read` / session access | `Connect` | session-only; admin/security-changing settings require Admin |

Additional classification rules:

- `SELECT ... INTO`, data-modifying CTEs, and writes with `RETURNING` are DML/write-class.
- `EXPLAIN ANALYZE` inherits the executed statement's write/lock/sequence/admin capability; plain `EXPLAIN` is read-class.
- Comments, string literals, and quoted identifiers do not trigger a capability. Real SQL tokens do.
- A statement that cannot be classified is treated as state-changing and is denied unless the session has the required write/admin authority.

## 5. Simple-Query Contract

For a Query (`Q`) message containing one or more statements:

1. Split the message with the existing statement splitter.
2. Classify and authorize every statement before executing the first statement.
3. If any statement is denied, emit one `ErrorResponse` with `42501`, execute no statement from the message, end/rollback any implicit batch transaction, and send the normal `ReadyForQuery` status.
4. If all statements are authorized, execute them in order under the existing implicit/explicit transaction model.
5. A single-statement message follows the same gate before execution.

This preflight is required so a permitted statement or sequence function earlier in the same batch cannot leave a side effect when a later statement is denied.

## 6. Extended-Protocol Contract

### Parse (`P`)

- Classify and authorize the statement before storing it as a prepared statement.
- A denied statement emits `42501` and is not stored as an executable portal; subsequent messages follow the existing error/discard-until-Sync behavior.

### Bind (`B`)

- Bind continues to construct parameters and result formats under the existing protocol rules.
- It cannot turn a denied Parse into an executable statement. A portal for a statement whose authorization cannot be re-established is not executable.

### Describe (`D`)

- Authorize the statement/portal before catalog interception or any metadata-only execution.
- A denied statement must not execute its query to determine columns. In particular, a denied locking/sequence SELECT must take no row lock and must not advance/reset a sequence.
- Existing RowDescription / NoData / ParameterDescription behavior for authorized statements is unchanged.

### Execute (`E`)

- Re-classify and re-authorize the portal immediately before execution. This catches grant/role-context changes after Parse.
- A denial emits `42501` and returns without calling the executor, lock registry, policy repository, or sequence function.
- Previously described rows must not be emitted as an execution bypass; a portal denied at Execute must not publish rows or retain side effects from its Describe.

### Sync (`S`)

- Existing implicit-transaction commit/rollback and failed-transaction handling remain unchanged; a denied Execute marks the transaction failed where the existing protocol does, and Sync must not commit denied work.

## 7. Catalog and Admin Contract

- Catalog queries are read-class and require the session's role/grant read authority before `PgCatalogService` is invoked.
- The existing #1094 guarantees remain: catalog source detection uses real `FROM`/`JOIN` positions, catalog interception applies only to read-only statements, and a catalog query that reads a user table with an enforced RLS policy is refused with `42501`.
- A catalog query cannot bypass a missing Select grant or an admin-only catalog classification.
- Policy administration is checked before `RowLevelPolicyRepository` or `RowLevelPolicyEngine` is touched.

## 8. Session Metadata Contract

- `session_authorization` equals the authenticated user name.
- `is_superuser` is `on` only for a configured Admin session and `off` for Reader and Writer sessions.
- Startup parameter status and subsequent `SHOW is_superuser` agree with the session role.
- No new wire parameter or protocol message is introduced.

## 9. Audit Contract

Each denial emits a structured event through the existing audit/logging facilities with:

- protocol = `Binary`;
- operation = `Startup`, `SimpleQuery`, `Parse`, `Describe`, or `Execute`;
- user, tenant, database;
- safe operation label and required role/database permission;
- SQLSTATE `42501`.

No credentials, bound parameters, or sensitive SQL text are written. Existing logging redaction and audit-store behavior are preserved.

## 10. Non-Regression Contract

- TLS minimum 1.2, password/SCRAM authentication, and encryption defaults remain unchanged.
- No new NuGet package, package/version change, protocol version change, or persistent schema migration is introduced.
- Existing server integration tests, compatibility smoke tests, RLS tests, transaction tests, sequence tests, and reopen/durability canaries remain green.
