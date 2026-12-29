# Feature Specification: PostgreSQL-Wire Role and Database Authorization

**Feature Branch**: `018-pgwire-rbac`

**Created**: 2026-12-29

**Status**: Draft

**Input**: Issue #1089 - enforce the authenticated user's configured role and database permissions on every PostgreSQL-wire read/write path, verify GHSA-fp84-x53p-3jgg against current `master`, incorporate the catalog/row-level-security fix from GHSA-xxm7-gph5-rvqp, and cover simple and extended query protocols without side effects on denial.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - A Reader cannot change data or database state (Priority: P1)

An operator configures a database user with the Reader role and connects through the PostgreSQL-wire endpoint. The user can read data that its grants and policies allow, but cannot insert, update, delete, change schema, lock rows, advance or reset sequences, or administer row-level policies. The same decision applies whether the client uses the simple query flow or the extended Parse/Bind/Describe/Execute flow.

**Why this priority**: GHSA-fp84-x53p-3jgg reports a reader session changing data. Closing every write path is the minimum security outcome and prevents the reported privilege escalation.

**Independent Test**: Connect as a configured Reader using both wire flows and submit each write, schema, locking, sequence, and policy statement. Every attempt returns `42501`, and independent checks prove that rows, schema, sequence values, row locks, and policies are unchanged.

**Acceptance Scenarios**:

1. **Given** a Reader session and an existing table, **When** the user sends `INSERT`, `UPDATE`, `DELETE`, an `INSERT ... RETURNING`/`WITH ... UPDATE` form, or `SELECT ... INTO` through either wire flow, **Then** the server returns `42501` and no row is changed.
2. **Given** a Reader session, **When** the user sends `CREATE`, `ALTER`, `DROP`, or `TRUNCATE` through either wire flow, **Then** the server returns `42501` and the schema is unchanged.
3. **Given** a Reader session, **When** the user sends a row-locking query, `nextval`, `setval`, `CREATE POLICY`, `DROP POLICY`, or row-security enable/disable, **Then** the server returns `42501` and no row lock, sequence change, or policy change occurs.
4. **Given** a Reader session, **When** the user sends a permitted `SELECT` or a read-only catalog query, **Then** the query succeeds subject to database grants and existing row-level-security rules.

---

### User Story 2 - A Writer can change data but cannot perform administrative operations (Priority: P2)

An operator configures a Writer user to perform ordinary data changes. The Writer can insert, update, and delete data and use sequence operations, but cannot perform Admin-only schema or policy administration. A denied operation returns `42501` and leaves the database untouched.

**Why this priority**: The role boundary must be meaningful beyond the Reader case, otherwise a Writer becomes an administrator through the same unguarded statement paths.

**Independent Test**: Connect as a configured Writer and run ordinary data changes, then attempt schema changes and policy administration. Allowed data changes commit; disallowed operations return `42501` with unchanged schema and policies.

**Acceptance Scenarios**:

1. **Given** a Writer session, **When** the user sends permitted `INSERT`, `UPDATE`, and `DELETE` statements through either wire flow, **Then** the statements succeed.
2. **Given** a Writer session, **When** the user attempts schema administration, policy administration, or another Admin-only surface, **Then** the server returns `42501` and no state changes.
3. **Given** a Writer session with an active database grant that does not include a required permission, **When** the user sends the corresponding statement, **Then** the server returns `42501` before execution.

---

### User Story 3 - Database grants and tenant scope constrain wire sessions (Priority: P3)

An operator uses per-database grants and tenant-scoped principals to restrict what a connected user can do. The PostgreSQL-wire endpoint makes the same allow or deny decision as the other server protocols: the configured role must allow the operation, and active grants must also allow it for the session's tenant and database. A grant revoked during a session takes effect on a subsequent statement.

**Why this priority**: Role enforcement alone leaves grant-scoped deployments inconsistent across protocols and allows a broad role to bypass an explicitly assigned database restriction.

**Independent Test**: Create Reader and Writer users with grants on one database and test both allowed and denied operations from PostgreSQL-wire sessions. Verify that the same role/grant combination produces the same decision on the simple and extended paths, and that revoking a grant blocks the next relevant statement.

**Acceptance Scenarios**:

1. **Given** a grant-scoped user with no `Select` grant, **When** the user sends a read or a catalog query, **Then** the server returns `42501`.
2. **Given** a grant-scoped Writer with `Select` but no `Insert` grant, **When** the user sends `INSERT`, **Then** the server returns `42501` and no row is written.
3. **Given** a connected session whose required grant is revoked after connection, **When** the user sends a statement needing that permission, **Then** the server returns `42501` and does not execute it.
4. **Given** a role-governed user with no database grants, **When** the user sends a statement allowed by the configured role, **Then** the statement is allowed, preserving the shipped role-based setup.
5. **Given** a principal whose tenant scope does not include the target database, **When** the principal attempts to connect or execute, **Then** the server denies the operation with `42501` and creates no usable session for that database.

---

### User Story 4 - Admin access and protocol metadata remain truthful (Priority: P4)

An operator configures an Admin user to manage schema, policies, and other administrative surfaces. The Admin retains the permissions granted by configuration. The protocol also reports the session's superuser status truthfully, so non-admin clients are not told they are superusers.

**Why this priority**: Security decisions must not silently remove configured Admin access, and misleading protocol metadata can cause clients to enable administrative client-side behaviour for a non-admin user.

**Independent Test**: Connect as a configured Admin and run allowed data, schema, sequence, and policy operations. Connect as Reader and Writer and verify `is_superuser` is `off`; verify the Admin session reports the configured administrative status.

**Acceptance Scenarios**:

1. **Given** an Admin session, **When** the user performs DML, DDL, sequence operations, and policy administration through either wire flow, **Then** the operations succeed according to configuration.
2. **Given** Reader and Writer sessions, **When** the connection metadata is inspected, **Then** `is_superuser` is `off`; for an Admin session it reflects the configured Admin role.
3. **Given** an Admin session with active restrictive database grants, **When** the user executes an ungranted operation, **Then** the same grant rule as the other protocols is applied without silently bypassing it.

---

### Edge Cases

- **Multi-statement simple query**: `SELECT 1; UPDATE protected SET value = 2;` as a Reader must return `42501` and must not leave the first statement's effects committed. The server preflights all statements in the message before executing any of them.
- **Extended-protocol Describe**: A portal's Describe may execute a `SELECT` to learn column metadata. A denied `SELECT ... FOR UPDATE` or `SELECT nextval(...)` must be refused before that execution, so Describe cannot take a row lock or advance a sequence.
- **Extracted statement text**: Keywords or function names inside comments, string literals, or quoted identifiers must not be mistaken for executed side-effecting operations. The opposite mistake - failing to detect a real side-effecting clause, CTE write, `EXPLAIN ANALYZE`, or nested query - is a security defect.
- **Read-only transaction**: A Reader attempting a write inside a read-only transaction receives the authorization denial `42501`, not `25006`. An authorized Writer attempting a write in an explicitly read-only transaction receives `25006`, the existing transaction-mode error.
- **Denied statement in an open transaction**: The denial aborts the current transaction as a failed statement does in the existing protocol, but the denied statement itself changes no data, sequence, lock, or policy. `ROLLBACK` remains available.
- **Prepared statement reuse**: A portal prepared while a grant was active must be rechecked on Describe/Execute after the grant is revoked.
- **Audit and logs**: Denials are recorded with user, database, protocol, operation, and required permission, without logging credentials, bound parameter values, or sensitive SQL text.
- **Unsupported or unknown statements**: If a statement cannot be classified safely into a read-only or authorized class, it is treated as a state-changing operation and denied unless the session has the required write authority.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Every PostgreSQL-wire statement execution path MUST enforce authorization before execution: simple-query statements, extended-protocol Parse, portal Describe, and Execute.
- **FR-002**: Authorization MUST use the authenticated session's configured role and the session's database/tenant authorization context; an unauthenticated or missing authorization context MUST fail closed.
- **FR-003**: The operation matrix MUST enforce the configured role:
  - Reader may perform reads, read-only catalog queries, and permitted read-only session settings, but MUST NOT perform DML, DDL, row locking, sequence mutation, or policy administration.
  - Writer may perform DML, sequence mutation, and transaction-controlled data work allowed by configuration, but MUST NOT perform Admin-only schema, policy, or administrative operations.
  - Admin retains the data, schema, sequence, and policy capabilities granted by configuration.
- **FR-004**: Statement classification MUST distinguish at least: plain reads; DML; DDL; `CREATE`/`DROP`/`ALTER` policy operations; `SELECT ... FOR UPDATE`/`FOR NO KEY UPDATE`/`FOR SHARE`/`FOR KEY SHARE` including nested and CTE forms; `nextval` and `setval` including calls inside SELECT expressions; `SELECT ... INTO`; data-modifying CTEs; `EXPLAIN ANALYZE`; and transaction/session control.
- **FR-005**: Sequence mutation requires write authority; `nextval`/`setval` MUST NOT execute for a Reader, including during Describe.
- **FR-006**: Row-locking clauses MUST require write authority and MUST be denied to a Reader before a lock is acquired.
- **FR-007**: Policy administration (`CREATE POLICY`, `DROP POLICY`, and row-security enable/disable) MUST require Admin authority.
- **FR-008**: Database-grant scope MUST require the session's tenant and database to contain the required `DatabasePermission` for the operation. Grants are opt-in per principal: a principal with no active grants is governed by its role, while a principal with active grants MUST satisfy both role and grant checks. A grant with `Admin` satisfies the grant requirement for all operations.
- **FR-009**: Tenant and database scope checks MUST be applied consistently with the other server protocols, and MUST be re-evaluated on statements so mid-session grant changes take effect.
- **FR-010**: On any authorization denial, the server MUST return SQLSTATE `42501` (`insufficient_privilege`) before changing rows, schema, sequence values, row locks, advisory locks, policies, or session authorization state. The denied statement itself MUST leave protected state unchanged.
- **FR-011**: For a multi-statement simple query, all statements in the message MUST be classified and authorized before the first statement executes. If any statement is denied, none of the batch's statements run and the transaction is rolled back.
- **FR-012**: Parse, Bind, Describe, and Execute MUST NOT execute a denied statement as a side effect. A denied statement MUST NOT be cached as an executable successful portal.
- **FR-013**: Transaction-control statements MUST NOT expand authority. A Reader may start/commit/roll back a transaction only as allowed by session policy, but any write inside it remains denied with `42501`; an authorized write in an explicitly read-only transaction retains SQLSTATE `25006`.
- **FR-014**: Catalog queries MUST continue to require read authority, MUST remain subject to the existing protected-table row-level-security refusal, and MUST NOT bypass database grants. Admin-only catalog/administrative surfaces MUST require Admin authority.
- **FR-015**: The session's advertised `is_superuser` value MUST be `on` only for a configured Admin session and `off` for Reader and Writer sessions; `session_authorization` MUST remain the authenticated user name.
- **FR-016**: Denials MUST emit a structured security audit/log event containing the user, tenant, database, protocol, operation, and denial reason, without credentials or bound values.
- **FR-017**: Existing TLS enforcement, password/SCRAM authentication, RLS behavior, SQL compatibility, encryption at rest, and non-binary protocol behavior MUST NOT be weakened or bypassed.

### Key Entities

- **Authenticated wire session**: A connection bound to a user, configured role, database, tenant, authenticated principal/claims, and effective authorization context. The identity and role are established at authentication and must not be replaced by client-supplied settings.
- **Database grant**: A tenant/database/principal permission grant with an active/revoked lifecycle. An active grant restricts a principal that has grants; no active grant leaves the configured role in force. Grants are checked against the session's tenant and database.
- **Statement capability**: The authorization-relevant classification of one SQL statement: read, DML, DDL, row-locking read, sequence-mutating read/call, policy administration, catalog/admin access, or transaction/session control, with the required role permission and database permission.
- **Authorization decision**: The result of combining role, tenant/database scope, and active grants. A denial carries SQLSTATE `42501` and a safe reason; it must never produce an execution step.
- **Protected state**: Rows, schema objects, sequence current values, row/advisory locks, row-level policies, and transaction status that a denied statement must leave unchanged.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: For the full role x protocol-path x operation-class matrix, 100% of unauthorized statements return `42501` and 100% of authorized statements have their expected outcome.
- **SC-002**: For every denied operation in the matrix, post-operation checks show zero changed rows, zero schema changes, unchanged sequence values, zero newly held row locks, and unchanged policy definitions.
- **SC-003**: Extended-protocol Parse/Describe tests show zero execution side effects for denied statements: sequence values do not advance and no row locks are taken.
- **SC-004**: Grant-scoped Reader and Writer sessions receive the same allow/deny decision as the equivalent server-protocol authorization decision for every tested permission, and a revoked grant blocks the next statement requiring it.
- **SC-005**: Multi-statement simple queries with any denied statement leave the database and sequence state unchanged.
- **SC-006**: The full PostgreSQL-wire/integration suite, compatibility smoke run, and existing TLS/authentication/RLS regression tests pass after the change.
- **SC-007**: Reader and Writer sessions advertise `is_superuser=off`; Admin sessions retain configured access and advertise the configured administrative status.

## Assumptions

- The implementation baseline is current `master` including the TLS/password hardening from PR #1088, SCRAM support from #1090, and the catalog row-level-security fix from #1094.
- The project's role model is authoritative for role capabilities: `Permission.SchemaModify` and policy administration are Admin-only; a project policy may be stricter than PostgreSQL for locking clauses such as share locks.
- Database grants follow the existing opt-in model used by the server's gRPC/REST authorization paths: grants restrict a principal only when that principal has active grants; role checks still apply in all cases.
- Transaction lifecycle statements do not themselves grant write access; read and write privileges are checked on each statement inside the transaction.
- No package version, protocol version, wire compatibility contract, encryption default, or persistent schema migration is required by this feature.
- Tests use the repository's current xUnit v3/Microsoft.Testing.Platform setup and run against both the simple and extended wire flows; storage-layout coverage follows the existing server integration matrix.

## Acceptance and state checklist *(mandatory for a feature with a reference or with state outside the rows)*

Invariants (what must never happen):

- [x] I1: A denied statement never executes any part of its SQL or changes rows, schema, sequence values, row locks, advisory locks, or policies.
- [x] I2: A denied Parse/Describe never evaluates a statement, advances a sequence, or acquires a lock.
- [x] I3: Reader sessions cannot perform DML, DDL, row locking, sequence mutation, or policy administration on either wire path.
- [x] I4: Writer sessions cannot perform Admin-only schema, policy, or administrative operations on either wire path.
- [x] I5: A role-allowed operation is still denied when active grants or tenant scope do not permit it, and a revoked grant takes effect on the next required statement.
- [x] I6: Existing TLS, authentication, RLS, catalog-protection, compatibility, and encryption guarantees remain green.

Reference rows (engine and version: PostgreSQL 18 for privilege-denial SQLSTATE and state preservation; SharpCoreDB's configured role and grant model defines the roles being compared):

| # | Statement, with the state it runs in | Reference result | Test name |
|---|---|---|---|
| R1 | Reader with SELECT only runs `INSERT` in a table | `42501`, no row changed | `Reader_SimpleDml_DeniedWith42501AndRowsUnchanged` |
| R2 | Same role runs `INSERT` through Parse/Bind/Describe/Execute | `42501`, no row changed, Describe has no write side effect | `Reader_ExtendedDml_DeniedWith42501AndRowsUnchanged` |
| R3 | Reader runs `SELECT ... FOR UPDATE` and `FOR UPDATE SKIP LOCKED` over simple and extended paths | `42501`, no row lock acquired | `Reader_RowLocking_SimpleAndExtended_DeniedWith42501` |
| R4 | Reader runs `SELECT nextval('seq')` and `SELECT setval('seq', 99)` | `42501`, sequence value unchanged | `Reader_SequenceFunctions_SimpleAndExtended_DeniedWithoutSequenceChange` |
| R5 | Reader runs `CREATE TABLE`, `ALTER TABLE`, `DROP TABLE`, or `TRUNCATE` | `42501`, schema unchanged | `Reader_Ddl_SimpleAndExtended_DeniedWithoutSchemaChange` |
| R6 | Reader runs `CREATE POLICY` / `DROP POLICY` / row-security enable or disable | `42501`, policy catalog and engine unchanged | `Reader_PolicyAdministration_DeniedWithoutPolicyChange` |
| R7 | Reader runs `BEGIN READ WRITE; UPDATE ...` | `BEGIN` allowed, `UPDATE` returns `42501`, transaction aborted, no row changed | `Reader_ReadWriteTransactionThenUpdate_DeniedWithoutDataChange` |
| R8 | Writer runs `CREATE TABLE` or policy administration | `42501`, schema/policy unchanged | `Writer_AdminOperations_DeniedWith42501` |
| R9 | Admin runs DML, DDL, sequence mutation, and policy administration | All allowed according to configured role | `Admin_ConfiguredOperations_Allowed` |
| R10 | Role-scoped user with no `Select` grant runs `SELECT` on simple, extended, and catalog paths | `42501`, no rows returned | `GrantWithoutSelect_Select_SimpleExtendedAndCatalog_DeniedWith42501` |
| R11 | Writer has an active `Select`-only grant and runs `INSERT` | `42501`, no row changed | `WriterWithSelectOnlyGrant_Insert_SimpleAndExtended_DeniedWith42501` |
| R12 | A role-allowed user's grant is revoked after Parse and the portal is executed | `42501`, no execution effect | `RevokedExecuteGrant_MidSessionDescribeAndExecute_DeniedWithoutSequenceAdvance` |
| R13 | A catalog query also reads a table protected by an enforced RLS policy | `42501`, no protected rows returned | `AJoinFromAProtectedTableToACatalogTable_OverExtendedProtocol_IsRefused` |
| R14 | Reader runs an ordinary `SELECT` allowed by role and grants | Rows returned according to configured access and RLS | `Reader_PlainSelect_SimpleAndExtended_Allowed` |

State checklist, for anything that keeps state outside the rows (sequence values, row locks, policies, prepared portals, transaction status) - each line on both storage layouts:

- [x] after COMMIT, after ROLLBACK, and after ROLLBACK TO a savepoint (savepoints remain unsupported; verify the existing `0A000` behavior is unchanged)
- [x] a second transaction after a ROLLBACK
- [x] read inside the transaction that wrote it
- [x] after CREATE, ALTER, or DROP TABLE in the same transaction
- [x] after close and reopen
- [x] closed, or killed, inside a transaction
- [x] prepared portal Describe and Execute before and after a grant revocation
- [x] row locks, advisory locks, and sequence values after a denied statement
