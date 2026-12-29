# Data Model: PostgreSQL-Wire Role and Database Authorization

**Feature**: `018-pgwire-rbac`  
**Date**: 2026-12-29

This feature adds no persistent database schema, migration, or external contract. The model below describes the in-memory authorization context, the derived statements/decisions, and the protected state that tests must prove unchanged after denial.

## 1. Authenticated Wire Session (in-memory)

Represents one TLS-authenticated PostgreSQL-wire connection.

| Field | Meaning | Validation / invariant |
|---|---|---|
| `SessionId` | Existing per-connection identifier | Unique and server-issued |
| `UserName` | Authenticated user name | Same value as `session_authorization`; never taken from a statement |
| `Role` | Configured `DatabaseRole` returned by authentication | Must be Reader, Writer, or Admin; never silently defaults to Reader for an authenticated configured user |
| `TenantId` | Authenticated tenant scope | Non-empty; must match tenant scope used for grant checks |
| `DatabaseName` | Target database bound at connection startup | Must exist and be the database used for every grant/tenant decision |
| `Principal` | Authenticated `ClaimsPrincipal` or equivalent immutable claims snapshot | Required for scope checks; retained for the connection lifetime so statements can be re-evaluated |
| `EffectiveAuthorizationContext` | Optional cached metadata (for example, whether the principal currently has active grants) | Must not be cached in a way that ignores revocation; permission decisions are evaluated at statement time |

**Lifecycle:**

```text
TLS startup + password/SCRAM authentication
        |
        v
Resolve configured role + tenant/principal + database
        |
        v
Authorize CONNECT using role + tenant scope + opt-in grants
        |
        v
Session active on one database
        |
        +--> each statement/portal decision re-evaluates statement capability + scope + current grants
        |
        v
Disconnect / rollback open transaction / release locks and notifications (existing behavior)
```

Text alternative for the lifecycle diagram: a connection completes TLS startup and password/SCRAM authentication, resolves the configured role, principal, tenant, and database, and authorizes CONNECT using the role, tenant scope, and opt-in grants. The active session is bound to one database. Every statement or portal decision re-evaluates statement capability, tenant scope, and current grants until disconnect, when the existing transaction rollback, lock, and notification cleanup runs.

A session cannot switch database, tenant, or role through SQL. A client-supplied setting cannot replace `Role`, `UserName`, or `TenantId`.

## 2. Database Grant (existing persistent entity, read-only use)

The existing `DatabaseGrant` model is not changed. The authorization layer reads it.

| Field | Meaning | Authorization use |
|---|---|---|
| `GrantId` | Unique grant identifier | Existing repository key |
| `TenantId` | Tenant scope | Must equal the session's tenant |
| `DatabaseName` | Target database | Must equal the session's database |
| `Principal` | User/role/service account | Must match the authenticated session user |
| `Permission` | `DatabasePermission` flags | Must contain the operation's required permission, or `Admin` |
| `IsGrantable` | Existing grant-management metadata | Not changed by this feature |
| `CreatedAt` | Creation timestamp | Existing repository behavior |
| `ExpiresAt` | Expiry timestamp | Expired grants do not count as active |
| `RevokedAt` (repository-managed) | Revocation state if present | Revoked grants never satisfy a decision |

**Active-grant rule:**

- A principal with no active grants is role-governed; role and tenant/database scope still apply.
- A principal with at least one active grant must satisfy both the role check and a matching active grant for the required permission on the session's tenant/database.
- A matching grant carrying `DatabasePermission.Admin` satisfies the grant requirement for any required database permission.
- The check returns deny on repository/storage errors (fail closed).
- The rule is evaluated atomically enough that a revocation cannot be missed between an "any grants" check and a permission read.

## 3. Statement Capability (derived, in-memory)

Produced by the classifier for one SQL statement before any execution. It is never persisted.

| Field | Meaning | Validation / invariant |
|---|---|---|
| `OperationKind` | Read, Dml, Ddl, RowLockingRead, SequenceMutation, PolicyAdministration, CatalogRead, CatalogAdmin, TransactionControl, SessionControl | One primary kind; additional capability flags may be set |
| `RequiredRolePermission` | One or more RBAC `Permission` flags | Must be satisfied by `RbacService.GetPermissionsForRole(session.Role)` |
| `RequiredDatabasePermission` | One or more `DatabasePermission` flags | Must be satisfied by an active grant when the principal is grant-scoped |
| `RequiresAdminRole` | Whether the operation is Admin-only | True for policy administration and admin-only catalog/administrative surfaces |
| `MayMutateRows` | Whether execution can change user rows | True for DML, write-returning CTEs, `SELECT INTO`, etc. |
| `MayMutateSchema` | Whether execution can change schema objects | True for DDL |
| `MayMutateSequence` | Whether execution can advance/reset a sequence | True for real `nextval`/`setval` expressions |
| `MayAcquireLocks` | Whether execution can acquire row/advisory locks | True for row-locking clauses and lock functions; authorization must deny the class before lock acquisition |
| `MayAdministerPolicy` | Whether execution can create/drop/toggle RLS policy | True for policy administration |
| `MayMutateTransaction` | Whether execution changes transaction lifecycle | True for `BEGIN`/`COMMIT`/`ROLLBACK` forms |
| `CanExecute` / `CanDescribe` | Whether the operation may execute at all or only provide metadata | Describe must never execute a side-effecting statement |
| `OperationLabel` | Safe label for error/audit logs | Must not include literals, parameters, credentials, or sensitive SQL text |
| `ClassificationConfidence` | Identified or conservative fallback | Fallback must require write/admin authority or deny |

### Required permission mapping

| Operation class | Role permission | Database permission |
|---|---|---|
| Plain `SELECT`, `VALUES`, read-only catalog query, read-only session setting | `Read` (and `SchemaRead` where appropriate) | `Select` |
| `INSERT` | `Write` | `Insert` |
| `UPDATE` | `Write` | `Update` |
| `DELETE` | `Write` | `Delete` |
| `MERGE` / data-modifying CTE | `Write` | `Insert` + `Update` (and `Delete` if the statement can delete) |
| `CREATE TABLE` | `SchemaModify` | `CreateTable` |
| `CREATE INDEX` | `SchemaModify` | `CreateIndex` |
| `ALTER` | `SchemaModify` | `Alter` |
| `DROP` / `TRUNCATE` | `SchemaModify` | `Drop` |
| Row-locking query (`FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`, `FOR KEY SHARE`, nested/CTE forms) | `Write` | `Update` |
| `nextval` / `setval` in any executable expression | `Write` | `Execute` |
| `CREATE POLICY`, `DROP POLICY`, row-security enable/disable | Admin role required | `Admin` |
| Admin-only catalog/administrative surface | Admin role required | `Admin` |
| Transaction lifecycle (`BEGIN`/`START TRANSACTION`, `COMMIT`/`END`, `ROLLBACK`/`ABORT`) | `Read` / session access | `Connect` (never grants write access) |
| Session-local read-only settings needed for RLS (`SET app.tenant`, `SET LOCAL`, `SHOW`, etc.) | `Read` / session access | `Connect` (admin/security-changing settings require Admin) |

Any statement containing more than one class uses the union/most restrictive requirement; a statement containing a write, sequence, lock, or admin capability is never treated as a pure read.

## 4. Authorization Decision (derived, in-memory)

| Field | Meaning | Invariant |
|---|---|---|
| `IsAllowed` | Final allow/deny result | False on any role, scope, grant, or classification failure |
| `ErrorCode` | SQLSTATE when denied | Always `42501` for a policy denial |
| `DenialReason` | Safe human-readable reason | No secret values; names the operation/required permission at most |
| `RequiredPermission` | The required role/database permission for diagnostics | Stable for a given statement class |
| `Protocol` | `Binary` | Used in audit events and cross-protocol consistency tests |
| `Operation` | `Startup`, `SimpleQuery`, `Parse`, `Describe`, `Execute` | Matches the actual protocol branch |
| `DecisionSource` | Role, TenantScope, GrantScope, Classification, or Configuration | Used to test each denial cause |

**Decision order:**

1. Resolve authenticated session context; missing/invalid context denies (`42501`, fail closed).
2. Reject an already-aborted transaction with its existing protocol error (`25P02`) before evaluating a new statement where applicable.
3. Classify the statement/capability.
4. Evaluate tenant/database scope against the session principal.
5. Evaluate the configured role permission and Admin-only requirement.
6. Evaluate grant restriction if the principal is grant-scoped.
7. Deny with `42501` before any execution; otherwise allow the statement to reach its existing branch.

An authorized Writer's write in an explicitly read-only transaction is handled by the existing `25006` transaction-mode path after authorization succeeds.

## 5. Protected State (must remain unchanged on denial)

| State | Owner / existing mechanism | Required before/after test |
|---|---|---|
| Rows and schema | Database engine / `IDatabase` | Row counts, row values, schema objects, and `GetLastChanges` unchanged |
| Sequence current values | Engine sequence registry / catalog snapshot | `nextval`/`setval`/`GetSequences` values unchanged |
| Row locks | `DatabaseInstance` row-lock registry / MVCC | No new lock owner, wait, or SKIP LOCKED effect |
| Advisory locks | `AdvisoryLockRegistry` | No new session/transaction lock or unlock effect |
| Row-level policies | `RowLevelPolicyRepository` + `RowLevelPolicyEngine` | Policy names, predicates, modes, engine cache unchanged |
| Transaction status | `PgWireTransaction` / `ClientSession` | No commit of denied work; failed-state and rollback semantics remain protocol-correct |
| Prepared statements/portals | `_preparedStatements` | A denied statement is not stored as a usable portal; denied Describe retains no described rows |
| Session metadata | `PgWireSessionSettings` / startup status | `is_superuser` matches role; `session_authorization` remains authenticated user |

The state checklist in [spec.md](./spec.md) requires these probes across both storage layouts and both wire flows.

## 6. Audit Event (existing logging/audit facilities)

No new persistent audit schema is required. Denials use the existing structured logging/security-audit mechanisms and include:

- timestamp;
- user name;
- tenant identifier;
- database name;
- protocol (`Binary`);
- protocol operation (`Startup`, `SimpleQuery`, `Parse`, `Describe`, `Execute`);
- safe operation label;
- required role/database permission;
- decision (`Denied`) and SQLSTATE `42501`.

Credentials, bound parameter values, and secret-bearing SQL text are never logged. Existing audit retention/ownership behavior is unchanged.
