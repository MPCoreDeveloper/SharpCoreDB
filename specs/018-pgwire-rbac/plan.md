# Implementation Plan: PostgreSQL-Wire Role and Database Authorization

**Branch**: `mpcoredeveloper-pg-wire-rbac-plan` (spec-kit feature directory `018-pgwire-rbac`) | **Date**: 2026-12-29 | **Spec**: [spec.md](./spec.md)

**Input**: Feature specification from `/specs/018-pgwire-rbac/spec.md`

**Note**: This plan is the output of `/speckit-plan`. Implementation is intentionally out of scope for this session; no source code is changed by this document set.

## Summary

The current PostgreSQL-wire handler authenticates a user and carries the configured role on `ClientSession`, but the simple-query and extended-protocol execution branches do not authorize statements against that role. `TryRunPolicyStatementAsync` runs policy changes before authorization, `Describe` can execute a portal's `SELECT` (including a locking query or `nextval`), and the startup `is_superuser` parameter is advertised as `on` for every user. Database grants are checked at startup but not on each statement, and the startup check does not use the opt-in grant rule that the other protocols use.

The implementation will add one shared, fail-closed authorization boundary in front of every wire execution branch. A pure statement classifier, built on the existing PostgreSQL tokenizer, maps each statement to an operation class and required role/database permissions. An authorizer combines the authenticated session's role, tenant/database scope, and active database grants. The simple-query flow preflights every statement in a message; the extended flow checks Parse, Describe, and Execute, with revalidation after a grant change. Denials return SQLSTATE `42501` before any execution, lock, sequence update, policy mutation, or batch side effect. No persistent schema, package version, protocol version, encryption default, or TLS/auth change is introduced.

## Technical Context

**Language/Version**: C# 15 / .NET 11 (`net11.0`, SDK pinned by `global.json`; no pin change)

**Primary Dependencies**: Existing `SharpCoreDB.Server.Core`, ASP.NET Core server hosting, the existing PostgreSQL-wire protocol, authentication, tenant-policy, database-grant, and row-level-policy services. No new NuGet packages.

**Storage**: Existing server databases and master catalog for tenants, grants, and policies. No new persistent tables or migrations. The only new state is per-connection in-memory authorization context.

**Testing**: xUnit v3 through the Microsoft.Testing.Platform executable; `SharpCoreDB.Server.IntegrationTests` with the existing TLS loopback `BinaryProtocolTestClient`, `TestServerFixture`, Npgsql wire tests, and direct handler conversations. `dotnet test` is not used.

**Target Platform**: Windows, Linux, and macOS server deployments; HTTPS/TLS minimum 1.2 remains enforced.

**Project Type**: Server library/protocol handler inside an existing multi-project repository.

**Performance Goals**: Preserve existing behavior for authorized queries. Role classification is local and allocation-light; grant lookup follows the existing in-memory master-catalog path and is only needed for principals with active grants. No benchmark or performance baseline is changed by this feature.

**Constraints**: Authentication and authorization must fail closed. TLS and encryption defaults must not be weakened. Wire-compatible SQL behavior must not regress. CI uses `SharpCoreDB.CI.slnf` with `--configfile NuGet.Config /p:UseSharpCoreDBPackage=false`. No package version, release metadata, or `global.json` change.

**Scale/Scope**: The PostgreSQL-wire endpoint only. The change is bounded to statement classification/authorization, session principal retention, request handling on simple and extended paths, protocol metadata for superuser status, regression tests, and `docs/CHANGELOG.md`. Non-binary protocols retain their contracts; shared authorization helpers may be reused so decisions stay consistent.

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

| Principle | Assessment | Evidence / requirement |
|---|---|---|
| I. Security and durability are non-negotiable | PASS | Role and grant enforcement is fail-closed and placed before every execution path. TLS, AES-256-GCM defaults, WAL, crash consistency, and reopen behavior are untouched. No encryption or durability shortcut is taken. |
| II. SQLite compatibility is a floor | PASS | No SQLite syntax or provider behavior is removed. The wire change affects authorization and error precedence only; existing SQL compatibility and PostgreSQL wire compatibility tests remain required. |
| III. Measured performance, reported honestly | PASS | No performance claim is made. Authorization adds a bounded local classification/decision step and no persisted or cross-protocol API change. No benchmark baseline is recorded or altered. |
| IV. Verified quality | PASS | Tests are written red-first for Reader, Writer, Admin, grant scope, simple/extended protocol, Describe, state preservation, and metadata. Build, full server integration suite, compatibility smoke, coverage floor, and Sonar gate are required before commit-ready. |
| V. Optional, modular capability | PASS | This is a security fix inside the existing server package, not a new product capability or package. No package version, release metadata, or server protocol surface is added. |
| Deployment constraints | PASS | HTTPS/TLS minimum 1.2 remains enforced; multiple user and system databases remain supported; no credentials or key material are added to logs or fixtures. |

**Post-Design Re-check**: PASS. The chosen design adds no persistent schema, no new dependency, no protocol downgrade, no performance-baseline change, and no violation requiring justification.

## Project Structure

### Documentation (this feature)

```text
specs/018-pgwire-rbac/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── contracts/
│   └── postgres-wire-authorization.md
├── checklists/
│   └── requirements.md
└── tasks.md
```

### Source Code (repository root)

```text
src/
└── SharpCoreDB.Server.Core/
    ├── BinaryProtocolHandler.cs
    ├── SessionManager.cs
    ├── PgWireSql.cs
    ├── PgWireSessionSettings.cs
    ├── PgWireTransaction.cs
    ├── Catalog/
    │   ├── PgCatalogQuery.cs
    │   └── PgCatalogService.cs
    └── Security/
        ├── DatabaseGrantsModel.cs
        ├── RbacService.cs
        ├── TenantAuthorizationPolicyService.cs
        ├── PgWireStatementClassifier.cs          # new, pure classification
        └── PgWireStatementAuthorizer.cs          # new, role + tenant + grant decision

tests/
└── SharpCoreDB.Server.IntegrationTests/
    ├── BinaryProtocolTestClient.cs
    ├── TestServerFixture.cs
    ├── PgWireStatementClassifierTests.cs         # new, pure classification matrix
    ├── PgWireAuthorizationDecisionTests.cs       # new, role/grant decision unit/integration tests
    ├── PgWireAuthorizationReaderTests.cs         # new, Reader simple + extended matrix
    ├── PgWireAuthorizationWriterTests.cs         # new, Writer boundaries
    ├── PgWireAuthorizationAdminTests.cs          # new, Admin access + metadata
    ├── PgWireAuthorizationGrantTests.cs          # new, grants, tenant, revocation
    ├── PgWireAuthorizationStateTests.cs          # new, state/side-effect probes
    └── existing PgWire*/BinaryProtocol*/Security tests

docs/
└── CHANGELOG.md
```

**Structure Decision**: The authorization logic belongs in `SharpCoreDB.Server.Core/Security` because all protocol handlers already depend on that project. Statement classification is kept separate from the SQL rewriter and catalog query helpers so the authorizer can be tested without executing SQL and can be called before every branch in `BinaryProtocolHandler`.

## Design Overview

### 1. Statement classification (new internal component)

Add an internal `PgWireStatementClassifier` that accepts one statement and returns a `PgWireStatementCapabilities` value describing:

- operation kind: read, DML, DDL, policy administration, sequence mutation, row-locking read, transaction/session control, catalog/admin;
- required RBAC `Permission`;
- required `DatabasePermission`;
- whether the statement can mutate rows, schema, sequences, locks, policies, or administrative state;
- a human-readable operation label for logs/errors.

The classifier must use the existing tokeniser and helper parsers (such as `PgWireSql`, `PgPolicySql`, and transaction classification) rather than substring matching. It must ignore comments, string literals, and quoted identifiers. It must detect top-level and nested forms, including:

- `SELECT`/`VALUES` reads, `SHOW`, and read-only session statements;
- `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `TRUNCATE`, data-modifying CTEs, `SELECT ... INTO`, and writes with `RETURNING`;
- `CREATE`, `ALTER`, `DROP`, `CREATE INDEX`, and `EXPLAIN ANALYZE`;
- row-locking clauses (`FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`, `FOR KEY SHARE`, including CTE and subquery forms);
- `nextval` and `setval` anywhere in an executable expression, including inside a `SELECT`;
- `CREATE POLICY`, `DROP POLICY`, and row-security enable/disable;
- transaction-control commands (`BEGIN`/`START TRANSACTION`, `COMMIT`/`END`, `ROLLBACK`/`ABORT`);
- catalog sources and admin-only catalog surfaces.

If the classifier cannot prove a statement is safe to classify, it returns a conservative state-changing capability and the authorizer denies it unless the session has write/admin authority. It returns no execution plan and never invokes the database.

### 2. Authorization decision (new internal component)

Add an internal `PgWireStatementAuthorizer` that combines:

1. authenticated session identity and role;
2. the session's tenant and database;
3. the authenticated principal/claims retained on the session;
4. the existing tenant/database scope policy;
5. active database grants, using the same opt-in semantics as the other server protocols.

The authorizer returns an allowed/denied decision with SQLSTATE `42501` and a safe reason. It must:

- deny if the role does not satisfy the required RBAC `Permission`;
- deny if the principal/tenant scope does not allow the database operation;
- when the principal has active grants, require a matching grant for the required `DatabasePermission`; a grant with `Admin` satisfies the grant requirement;
- when the principal has no active grants, preserve role-governed access;
- fail closed if the authorization store cannot be read or the session has no usable principal;
- re-evaluate on each relevant statement so grant revocation takes effect;
- expose a single decision operation rather than a non-atomic `HasAnyGrants` followed by a separate permission check.

Existing `DatabaseAuthorizationService` / `DatabaseGrantsRepository` behavior is the source of truth for grant storage and expiry. A single canonical decision method will be added or extracted if needed so the binary path, and any already-consistent callers, cannot drift on the opt-in rule. The binary startup CONNECT check will use the same rule; this fixes the current inconsistency where a grantless role-governed user can be rejected by a direct `AuthorizeOperationAsync` call.

### 3. A single execution boundary in `BinaryProtocolHandler`

`BinaryProtocolHandler` will call the authorizer before any branch that can execute, lock, mutate, or intercept a statement:

- **Simple query (`HandleQueryAsync` / `ExecuteSimpleStatementAsync`)**: split the message, classify and authorize all statements before running the first one. If any statement is denied, send `42501`, do not execute any statement, and leave the implicit transaction rolled back. This prevents an allowed earlier statement or sequence function in the same message from leaking a side effect.
- **Extended Parse (`HandleParseAsync`)**: classify and authorize the SQL before storing a portal. Denied SQL returns `42501` and is not executable by a later Describe/Execute.
- **Describe (`HandleDescribeAsync`)**: authorize the portal/statement before catalog interception, session statements, or the metadata-only execution of a `SELECT` portal. A denied write, locking read, sequence call, or policy statement must not run its query to discover columns.
- **Execute (`HandleExecuteAsync`)**: re-classify and re-authorize the stored portal immediately before execution. This catches role/grant changes after Parse and prevents stale described rows or a prepared portal from becoming an authorization bypass.
- **Policy and session handlers**: authorization runs before `TryRunPolicyStatementAsync` and before settings/transaction-control handling that could change state. Session-local read-only settings needed for RLS (for example `app.tenant`) remain usable for Readers.
- **Catalog path**: authorize catalog reads under the read/select capability and keep the existing protected-table refusal from #1094. A catalog query cannot bypass grants or RLS. Administrative catalog surfaces require Admin capability.

The existing error-precedence rules for an already-aborted transaction and an explicitly read-only authorized transaction remain intact. A new authorization denial is always `42501`; `25006` is reserved for a statement that the authenticated role is otherwise allowed to attempt but that conflicts with the transaction's read-only mode.

### 4. Role and grant mapping

The normative mapping is in [contracts/postgres-wire-authorization.md](./contracts/postgres-wire-authorization.md). In summary:

| Statement class | RBAC requirement | Database permission requirement |
|---|---|---|
| Plain read / catalog read / read-only setting | `Permission.Read`, `Permission.SchemaRead` where applicable | `DatabasePermission.Select` |
| `INSERT` / `UPDATE` / `DELETE` | `Permission.Write` | `Insert` / `Update` / `Delete` |
| `CREATE TABLE` / `CREATE INDEX` | `Permission.SchemaModify` | `CreateTable` / `CreateIndex` |
| `ALTER` | `Permission.SchemaModify` | `Alter` |
| `DROP` / `TRUNCATE` | `Permission.SchemaModify` | `Drop` |
| Row-locking read | `Permission.Write` | `Update` |
| `nextval` / `setval` | `Permission.Write` | `Execute` |
| `CREATE`/`DROP POLICY`, row-security enable/disable | Admin role (`SchemaModify` surface) | `Admin` |
| Admin-only catalog/administrative surface | Admin role | `Admin` |
| Transaction/session lifecycle | `Permission.Read` / session access | `Connect` (does not expand write authority) |

The classifier and contract must keep this table aligned; tests cover every row on both wire paths. The project policy intentionally treats every row-locking clause as write-class, even share-lock forms, because a Read-only session must not be able to affect concurrency state.

### 5. Truthful protocol metadata

Change the startup/parameter-status path so `is_superuser` is `on` only when the authenticated role is Admin and `off` for Reader and Writer. `session_authorization` stays the authenticated user name. `SHOW is_superuser` and startup reporting must agree. This is protocol metadata only and grants no new capability.

### 6. Uniform denial and state preservation

On every denial:

- write a PostgreSQL `ErrorResponse` with SQLSTATE `42501` and a safe message;
- mark the current implicit/explicit transaction failed where the protocol requires it, without committing partial effects;
- do not call the database executor, policy repository, catalog model execution, row-lock registry, sequence function, or advisory-lock acquisition;
- do not store a denied extended statement as a usable portal;
- log a structured denial event (user, tenant, database, protocol, operation, required permission) without credentials, bound values, or sensitive SQL text.

The denial path must be tested with before/after probes for rows, schema, sequence values, row locks, advisory locks, policy definitions/engine state, and transaction status on both storage layouts that the server integration fixture supports.

### 7. Test harness and coverage

Extend `BinaryProtocolTestClient` only as needed to send explicit simple and extended conversations and to make Parse/Bind/Describe/Execute sequencing visible to tests. The primary new tests should live in:

- `PgWireStatementClassifierTests.cs` - pure classifier matrix, including comment/literal false positives and nested/CTE/function forms.
- `PgWireAuthorizationDecisionTests.cs` - authorizer role, tenant, grant, fail-closed, and revocation decision tests.
- `PgWireAuthorizationReaderTests.cs` - Reader simple and extended paths, including Describe side effects, comments/literals, CTE writes, `SELECT INTO`, `EXPLAIN ANALYZE`, row locking, sequences, policy statements, DDL, and transaction-control interaction.
- `PgWireAuthorizationWriterTests.cs` - Writer data-change/sequence access and Admin-only denials.
- `PgWireAuthorizationAdminTests.cs` - Admin data/schema/sequence/policy access and truthful `is_superuser`/`session_authorization` metadata.
- `PgWireAuthorizationGrantTests.cs` - tenant scope, active grant allow/deny, Admin grant override, grantless role-governed users, revocation mid-session, and consistency with the existing grant service semantics.
- `PgWireAuthorizationStateTests.cs` - state-preservation probes for denied operations.

Use the existing fixture's `StorageMode` and `ConcurrencyMode` dimensions where locking or storage state is involved. New tests are not performance benchmarks and do not need a `Performance` trait.

## Implementation Sequence

1. **Classification foundation**: add the statement capability model and token-based classifier with focused unit/integration tests that assert classification without executing SQL; include false-positive tests for comments/literals and false-negative tests for nested/CTE/function forms.
2. **Authorization decision**: add the shared role + tenant + grant decision path, including the opt-in grant rule and fail-closed handling; wire the session/principal context. Verify existing gRPC/REST/grant tests remain green.
3. **Simple-query gate and batch preflight**: insert authorization before execution and transaction/policy/session handling; prove Reader denials return `42501` and batch rollback preserves state.
4. **Extended-protocol gate**: insert Parse/Describe/Execute checks, including portal metadata execution protection and grant revocation rechecks.
5. **Policy, catalog, and metadata hardening**: gate policy administration before repository writes; classify catalog/admin surfaces; correct `is_superuser`; ensure catalog RLS refusal remains intact.
6. **Regression and documentation**: add the full role/grant/state matrix, update `docs/CHANGELOG.md` with user-visible behavior change, build, run targeted and full server suites, compatibility smoke, coverage check, and Sonar gate.

## Validation Strategy

- Build `tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj -c Release -f net11.0`.
- Run focused MTP filters for the new `PgWireAuthorization*` classes, then the existing `PgWireRowLevelSecurityTests`, `PgWireSqlStateTests`, `BinaryProtocol*`, `AuthenticationTests`, `DatabaseGrants*`, `SessionGrantEnforcementTests`, and `CrossProtocolGrantsEnforcementTests`.
- Run the CI-filtered server integration suite and the compatibility smoke flow described in [quickstart.md](./quickstart.md).
- Verify the coverage floor and 50% new-lines expectation; run the repository's SonarCloud gate review before calling implementation ready.
- No step in this plan authorizes commit, push, merge, pack, or publish by itself; those remain governed by repository policy.

## Complexity Tracking

No constitution violations require justification. The design adds two small internal components to avoid duplicating security decisions between simple and extended paths; this is intentional and covered by focused tests.
