# Research: PostgreSQL-Wire Role and Database Authorization

**Feature**: `018-pgwire-rbac`  
**Date**: 2026-12-29  
**Baseline**: `master` at `0298aefaf52e1a1e9ef814c97fa32bea626d5ae9` (includes PR #1088 TLS/password/SCRAM and PR #1094 catalog/RLS hardening)

## Scope of Investigation

This research verifies issue #1089 and GHSA-fp84-x53p-3jgg against the current baseline and identifies the existing building blocks that should be reused. It is a design investigation only; no source code is changed.

## Findings

1. **The authenticated role is present on the session, but statement execution does not use it.**  
   `BinaryProtocolHandler.AuthenticateAndCreateSessionAsync` authenticates through `UserAuthenticationService`, passes `authResult.Role` to `SessionManager.CreateSessionAsync`, and stores the role on `ClientSession`. `HandleQueryAsync` and `HandleExecuteAsync` route statements to transaction handling, session statements, catalog handling, row-level-policy checks, and then `connection.Database.ExecuteSQL` / `ExecuteQuery` without an RBAC or `DatabasePermission` check. `AllowWriteAsync` currently checks only the row-level write policy. This reproduces the advisory's core claim: the configured role is not enforced on the write path.

2. **Extended protocol has a metadata-time execution side effect.**  
   `HandleDescribeAsync` describes a portal (`kind == 'P'`) by running its `SELECT` through `QueryPortal` to learn columns, and may call `ApplyRowLocksAsync`. For a `SELECT nextval(...)` or a locking read, a Reader could cause a sequence change or row lock during Describe even if Execute were later denied. Authorization must therefore precede Describe's metadata execution, not only Execute.

3. **Policy administration is intercepted before the database executor.**  
   `TryRunSessionStatementAsync` calls `TryRunPolicyStatementAsync`, which opens the policy repository and mutates the policy catalog/engine for `CREATE POLICY`, `DROP POLICY`, and row-security enable/disable. There is no role check in that handler. The authorization gate must run before this branch.

4. **Transaction commands are handled before the general statement branches.**  
   `HandleQueryAsync` and `HandleExecuteAsync` classify transaction commands through `PgWireTransaction.Classify` and call `RunTransactionCommandAsync` before general statement authorization. The plan must explicitly classify/authorize transaction control and ensure it never grants write authority. PostgreSQL 18 permits `BEGIN`/`COMMIT`/`ROLLBACK` for a role without table write privileges, so a Reader should be allowed to manage a transaction lifecycle while every write inside it remains denied with `42501`. This differs from simply mapping transaction commands to `DatabasePermission.Insert`; no grant expansion is permitted.

5. **Row-locking clauses and side-effecting functions are not classified as writes for authorization.**  
   `PgWireSql.WriteCommand` is used for read-only transaction refusal and detects top-level DML, `SELECT INTO`, and locking clauses, but sequence functions executed inside a `SELECT` are not covered by an authorization decision. The new classifier must separately detect real `nextval`/`setval` calls in executable expressions and classify row-locking clauses. Comments, string literals, and quoted identifiers must be ignored via the existing tokeniser. The merged catalog-row-level-security fix from #1094 already tightened source detection; this feature must preserve that behavior.

6. **Grant enforcement is inconsistent across the wire and other protocols.**  
   `DatabaseAuthorizationService` documents that grants are opt-in per principal and exposes `HasAnyGrantsAsync`. `GrpcAuthorizationInterceptor` checks `HasAnyGrantsAsync` before requiring a grant. `SessionManager.CreateSessionAsync` enforces grants only when the principal has active grants and also has an Admin-role bypass. The wire startup path calls `AuthorizeOperationAsync(... Connect ...)` directly when the service is wired and does not perform the opt-in check. A shared canonical decision method is needed so a grantless role-governed user is not rejected, a grant-scoped user cannot bypass an active grant, and the binary path does not drift from the other protocols.

7. **The role-to-permission model already exists.**  
   `DatabaseRole` is `Reader`/`Writer`/`Admin`; `Permission` defines `Read`, `Write`, `SchemaModify`, `Transaction`, `SchemaRead`, `ManageUsers`, and related flags. `RbacService.GetPermissionsForRole` maps:
   - Reader: read, schema read, vector search, metrics;
   - Writer: Reader plus write, transaction, batch;
   - Admin: Writer plus schema modify, create database, manage users, diagnostics.

   `DatabasePermission` has `Connect`, `CreateTable`, `Select`, `Insert`, `Update`, `Delete`, `Execute`, `CreateIndex`, `Alter`, `Drop`, `ManageUsers`, `Admin`, and `All`. The implementation should map each statement to one RBAC permission requirement and one database permission requirement, and deny if either check fails.

8. **The protocol advertises superuser status unconditionally.**  
   `BinaryProtocolHandler` sends `ParameterStatus("is_superuser", "on")` for every authenticated user, and `PgWireSessionSettings` defaults `is_superuser` to `"on"`. This is misleading for Reader and Writer sessions and should become role-dependent as part of the same security boundary.

## Decisions

### D1. Use one token-based statement classifier for all statement branches

**Decision:** Add a pure internal statement classifier that uses the existing PostgreSQL tokeniser (`PgWireSql.Significant` and related helpers) and existing policy/transaction parsers. It returns capability flags, required RBAC/database permissions, and an operation label. It never executes SQL or touches the database.

**Rationale:** Regex checks over raw SQL are vulnerable to comments, literals, CTEs, nested expressions, and alternate spellings. A shared classifier prevents simple and extended paths from developing different rules. The existing tokeniser already ignores comments and literals and is the same foundation used by the #1094 catalog fix.

**Alternatives considered:**

- Per-branch ad-hoc string checks in `HandleQueryAsync` and `HandleExecuteAsync`: rejected; the two paths would drift and could miss nested forms.
- Reuse `PgWireSql.WriteCommand` alone: rejected; it identifies locking clauses and top-level writes for the read-only transaction error, but does not encode RBAC/database grant requirements or sequence/function side effects in a row-returning expression.
- Full SQL parser dependency: unnecessary and risks changing SQL compatibility; the existing token-based parser plus existing policy/transaction helpers is sufficient and easier to test.

### D2. One authorization gate before any execution branch

**Decision:** Introduce a single authorization gate called before transaction handling, session/policy statements, catalog interception, and engine execution. The gate checks role, tenant/database scope, and active grants in that order and fails closed.

**Rationale:** The current branches execute or intercept queries before reaching any common security check. Placing the gate at the common boundary guarantees that future branches cannot accidentally execute unauthenticated work. Keeping role and grant checks in one decision method avoids the known two-read race between `HasAnyGrantsAsync` and `AuthorizeOperationAsync`.

**Alternatives considered:**

- Add checks inside each branch: rejected; easy to miss a branch such as policy statements or Describe's metadata execution.
- Check only in the database engine: rejected; the wire endpoint intercepts catalog, policy, session, transaction, and lock paths before the engine, and the database engine does not know the wire session's principal/tenant context.

### D3. Preflight simple batches and revalidate extended portals

**Decision:** For a multi-statement simple-query message, split and authorize every statement before executing the first one. For the extended protocol, authorize at Parse (early rejection), before Describe executes any portal query, and again immediately before Execute.

**Rationale:** A simple query comprising an allowed statement followed by a denied statement must not leak an earlier data or sequence side effect. Extended portals can be prepared before a grant is revoked; checking once at Parse is insufficient. Describe can execute a portal SELECT, so gating Execute alone leaves a lock/sequence side effect open.

**Alternatives considered:**

- Check each statement immediately before execution in the simple loop only: rejected; earlier statements in the same implicit transaction could commit or advance a non-transactional sequence before the later denial.
- Check only at Parse for extended protocol: rejected; grant revocation and Describe side effects would bypass the check.

### D4. Grant semantics: role always required; active grants are opt-in restrictions

**Decision:** Effective authorization requires the role permission on every statement. When the principal has active database grants, the statement must also match a grant for the session tenant/database containing the required `DatabasePermission` (or `Admin`). When the principal has no active grants, role-governed access remains. The decision is evaluated through a single canonical service/repository operation so binary, gRPC, and REST paths do not drift. Admin sessions with active restrictive grants are subject to the same grant rule; an Admin without grants retains configured Admin access.

**Rationale:** This matches the documented opt-in behavior and the gRPC/REST grant checks, while fixing the binary startup check that currently calls `AuthorizeOperationAsync` without first applying the opt-in rule. Grant tokens are tenant/database-scoped and can be revoked; per-statement evaluation is required for revocation to take effect. Making the check atomic avoids allowing a statement between a "has any grant" check and a permission read after a concurrent revocation.

**Alternatives considered:**

- Enforce grants only at connection: rejected; a revoked grant would remain effective for the life of the connection, contrary to the requirement to apply grants consistently.
- Treat every grantless principal as denied when the grant service is wired: rejected; the shipped configuration has role-governed users without grants, and existing gRPC tests explicitly protect that case.
- Let Admin bypass active grants: rejected for the per-statement binary decision because the current gRPC/REST interceptor applies grant checks to all principals with active grants; a role-only bypass would recreate cross-protocol inconsistency. A deployment that wants grantless Admin access simply has no active restrictive grants for that principal.

### D5. Explicit permission mapping

**Decision:** Use the mapping in the contract:

- Plain reads, catalog reads, read-only settings: `Permission.Read` (and `Permission.SchemaRead` where the operation is schema metadata) with `DatabasePermission.Select`.
- DML: `Permission.Write` with the corresponding `Insert`/`Update`/`Delete`/`Execute` database permission.
- DDL: `Permission.SchemaModify` with `CreateTable`/`CreateIndex`/`Alter`/`Drop`.
- Row-locking read: `Permission.Write` with `DatabasePermission.Update`.
- `nextval`/`setval`: `Permission.Write` with `DatabasePermission.Execute`.
- Policy administration: Admin role / `SchemaModify` with `DatabasePermission.Admin`.
- Transaction/session lifecycle: `Permission.Read`/session access with `DatabasePermission.Connect`; it does not grant write permission.
- Unknown or unclassifiable statements: conservative write/admin capability; deny unless the required authority is demonstrably present.

**Rationale:** The mapping follows the existing `Permission`/`DatabasePermission` names, keeps Reader/Writer/Admin boundaries consistent with `RbacService`, and gives grant-scoped users a permission to require for each operation. Database permissions are database-level flags, so the closest existing flag is used rather than adding a persistent permission schema.

**Alternatives considered:**

- Use only RBAC role checks and ignore `DatabasePermission`: rejected by issue #1089's acceptance criteria and existing grant tests.
- Add new permission enum values or persisted grant columns: rejected; this would be a schema/API change and package-level compatibility burden not needed for the fix.
- Map transaction commands to `Insert`: rejected because a Reader may legitimately run a transaction lifecycle; write statements inside the transaction are separately denied.

### D6. Row-lock and sequence side effects require write authority

**Decision:** Treat every row-locking clause as a write-class operation in this server, including share-lock forms, and require `Permission.Write` plus `DatabasePermission.Update`. Treat `nextval` and `setval` as sequence-mutating calls requiring `Permission.Write` plus `DatabasePermission.Execute`. Detect them anywhere in an executable expression, not just as the first token.

**Rationale:** A Reader must not take locks or mutate sequence state. PostgreSQL requires `UPDATE` privilege for `FOR UPDATE` and sequence-mutating functions require sequence privileges; treating share locks as write-class is an intentionally stricter project policy that preserves the invariant that a Reader cannot alter lock state. Using `Execute` for function-call grants is the closest existing database permission and prevents a grant-scoped Writer from mutating sequences without a function/execute grant.

**Alternatives considered:**

- Allow share locks for Readers: rejected under the stricter invariant; it can still block writers and creates a concurrency side channel.
- Detect sequences only when the first keyword is `SELECT`: rejected; `nextval`/`setval` can appear in projections, expressions, CTEs, and `RETURNING` clauses.

### D7. Denial precedence and non-execution

**Decision:** An authorization denial returns `42501` before execution. Authentication/connection failures keep their existing SQLSTATEs. An already-aborted transaction may still produce `25P02`; an explicitly read-only transaction still produces `25006` for an authorized write, but a Reader attempting a write in any transaction gets `42501` because authorization runs before the read-only-mode refusal. A denial marks the current transaction failed where required but does not execute the denied statement.

**Rationale:** `42501` is the PostgreSQL `insufficient_privilege` contract required by the issue. Keeping `25006` for an authorized Writer in an explicitly read-only transaction preserves existing session settings behavior. Gating before the read-only check ensures a Reader cannot use transaction mode to turn a privilege error into a different path.

**Alternatives considered:**

- Return `25006` for a Reader write inside a read-only transaction: rejected; the user lacks privilege, and the acceptance criterion requires `42501` on denial.
- Return `42501` for an authorized Writer whose transaction is read-only: rejected; that is a transaction-mode error, not an authorization failure.

### D8. Catalog behavior stays aligned with the #1094 RLS fix

**Decision:** Authorize catalog reads under Select before catalog interception; keep the existing refusal for a catalog query that reads an enforced-RLS user table; classify admin-only catalog sources/operations as Admin. A catalog query must not become a shortcut around database grants.

**Rationale:** The catalog service executes rewritten SQL directly through the engine and historically bypassed RLS (GHSA-xxm7-gph5-rvqp). #1094 already fixed the mixed protected-table path and restricted interception to read-only statements. This feature must not regress it and must add the missing grant/role check on that same path.

**Alternatives considered:**

- Apply authorization only after `TryHandleCatalogQuery` returns rows: rejected; catalog execution can access user tables and must be gated before execution.
- Treat all catalog reads as exempt from grants: rejected; a grant-scoped user without Select must not read metadata or user rows through a catalog join.

### D9. Report `is_superuser` from the authenticated role

**Decision:** Make `is_superuser` role-dependent (`on` only for Admin), both in startup parameter status and in session settings/SHOW. Keep `session_authorization` as the authenticated user.

**Rationale:** The current unconditional `on` is inaccurate for Reader and Writer and can encourage client-side administrative behavior. It is cheap to correct while touching session metadata.

**Alternatives considered:**

- Leave the parameter unchanged: rejected; it is a misleading security signal in the same protocol surface.

### D10. Testing and verification strategy

**Decision:** Write focused xUnit v3 tests first, using direct binary conversations so simple and extended messages are controlled byte-for-byte. Prove each denial with state probes (rows, schema, sequence value, row-lock registry, advisory-lock registry, policy repository/engine, transaction status). Cover comments/literals as negative classification inputs and CTE/nested/`EXPLAIN ANALYZE`/`RETURNING` forms as positive detection inputs. Add grant/tenant/revocation tests using the existing grant repository and service, then run the existing server integration and compatibility smoke suites.

**Rationale:** Npgsql may send Parse/Bind/Describe/Execute together, hiding which message caused a side effect. Direct protocol tests make the order observable. Existing xUnit v3/MTP and `TestServerFixture` are the repository standard and already support TLS, storage mode, and concurrency mode variations.

**Alternatives considered:**

- Test only through Npgsql: rejected for side-effect timing and Describe coverage; Npgsql remains useful as a compatibility client test.
- Run only the new tests: rejected; existing TLS, authentication, RLS, catalog, transaction, and sequence suites are required regression canaries.

### D11. No persistent schema, package, or release changes

**Decision:** Keep the implementation inside the existing server package and in-memory session state. Do not add package versions, database migrations, protocol version changes, or release metadata changes.

**Rationale:** This is a server-side security fix using existing `DatabasePermission` and RBAC models. A schema migration would complicate compatibility and is unnecessary.

**Alternatives considered:**

- Add persisted per-table or per-sequence permissions: rejected; out of scope for #1089 and would create a new public/configuration surface.

## Unresolved Questions

None. The scope, role boundaries, SQLSTATE behavior, grant opt-in rules, protocol paths, and test matrix are defined by issue #1089, the two advisories, and current repository contracts.
