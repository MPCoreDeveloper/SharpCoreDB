# Quickstart Validation Guide: PostgreSQL-Wire Role and Database Authorization

**Feature**: `018-pgwire-rbac`  
**Date**: 2026-12-29  
**Purpose**: Validate the implemented authorization boundary end-to-end after `/speckit-implement`. This guide contains validation scenarios and commands only; no implementation code is included.

## Prerequisites

- .NET 11 SDK pinned by `global.json`; target `net11.0`.
- A local repo checkout at the feature commit.
- The server integration test project builds; no package versions may be added or changed.
- `python`/`python3` and `requests` are available for the compatibility smoke script.
- Ports used by the smoke runner (default HTTPS `8443`, PostgreSQL-wire `5433`) are free.
- On Linux, run the MTP executable through the generated host or `dotnet <test-host.dll>` if the platform-specific executable extension differs.

## 1. Build the affected test project

From the repository root:

```powershell
dotnet build tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj -c Release -f net11.0
```

Expected: clean build for the changed server/test code. Existing unrelated warnings are acceptable; new compiler errors or authorization-related warnings are not.

## 2. Run focused authorization regressions

The test project uses xUnit v3/Microsoft.Testing.Platform; `dotnet test` is not supported. Run the test host directly on Windows. On other platforms use the equivalent generated executable or `dotnet tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.dll`.

```powershell
tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe `
  -filterVSTest "FullyQualifiedName~PgWireAuthorization|FullyQualifiedName~PgWireStatementClassifier"
```

Expected: all role/grant/state/metadata tests pass, including the acceptance rows in [spec.md](./spec.md).

### 2.1 Role and protocol-path checks

Validate the following before moving to the full suite:

| Session | Operation | Simple query | Extended protocol | Required result |
|---|---|---|---|---|
| Reader | `SELECT 1` / ordinary allowed `SELECT` | allowed | allowed | rows returned |
| Reader | `INSERT` / `UPDATE` / `DELETE` | denied | denied | `42501`, no rows changed |
| Reader | `CREATE TABLE` / `ALTER` / `DROP` / `TRUNCATE` | denied | denied | `42501`, schema unchanged |
| Reader | `SELECT ... FOR UPDATE` / share-lock forms | denied | denied; Describe takes no lock | `42501`, no lock |
| Reader | `nextval` / `setval` | denied | denied; Describe does not advance the sequence | `42501`, sequence unchanged |
| Reader | `CREATE POLICY` / `DROP POLICY` / RLS enable-disable | denied | denied | `42501`, policy unchanged |
| Writer | `INSERT` / `UPDATE` / `DELETE` | allowed | allowed | expected rows changed |
| Writer | sequence functions | allowed when granted | allowed when granted | sequence changes as expected |
| Writer | schema/policy/admin surfaces | denied | denied | `42501`, no change |
| Admin | DML / DDL / sequence / policy administration | allowed | allowed | configured behavior retained |

Also verify:

- A simple multi-statement query with an allowed statement followed by a denied statement changes no data, schema, or sequence state.
- Comments and string literals mentioning `nextval`, `FOR UPDATE`, `CREATE POLICY`, or `DROP TABLE` do not cause an authorized read to be misclassified; real clauses/CTE/`EXPLAIN ANALYZE` forms are still caught.
- Reader and Writer startup metadata reports `is_superuser=off`; Admin reports the configured administrative status; `session_authorization` is the authenticated user.

### 2.2 Grant and tenant checks

Run the grant-focused tests:

```powershell
tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe `
  -filterVSTest "FullyQualifiedName~PgWireAuthorizationGrant|FullyQualifiedName~GrantEnforcement"
```

Confirm:

- A grantless role-governed user retains configured role access.
- A principal with active grants must hold a matching active grant for the session tenant/database.
- An active grant carrying `Admin` satisfies the grant requirement.
- Revoking a grant after connection blocks the next statement requiring it, including a previously parsed portal at Execute.
- A tenant-scoped principal cannot connect to or execute against a database outside its scope.

### 2.3 State-preservation checks

Run the authorization state tests:

```powershell
tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe `
  -filterVSTest "FullyQualifiedName~PgWireAuthorizationState"
```

For each denied operation, compare before/after state for:

- rows and schema;
- sequence current values;
- row-lock and advisory-lock registries;
- policy repository/engine;
- transaction status and prepared portal cache.

Repeat locking/transaction scenarios on both storage layouts supported by the integration fixture. Existing reopen/durability canaries must remain green.

## 3. Run adjacent regression suites

Run the relevant existing PostgreSQL-wire and security tests:

```powershell
tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe `
  -filterVSTest "FullyQualifiedName~PgWireRowLevelSecurity|FullyQualifiedName~PgWireSqlState|FullyQualifiedName~PgWireSession|FullyQualifiedName~BinaryProtocol|FullyQualifiedName~AuthenticationTests"
```

Expected: all pass. In particular, the #1094 catalog/RLS bypass regressions must still pass and the #1088/#1090 TLS/authentication/SCRAM behavior must be unchanged.

## 4. Run the server integration suite

Use the CI filter to exclude debug/manual/performance categories:

```powershell
tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe `
  -filterVSTest "Category!=Debug&Category!=Manual&Category!=Performance"
```

Expected: zero failures. Record the pass/fail count and the revision tested.

## 5. Run compatibility smoke

From the repository root, using PowerShell 7 if available (Windows PowerShell can run the runner with `powershell -File` if it supports the script):

```powershell
pwsh tests/CompatibilitySmoke/run-smoke.ps1
```

Expected: the smoke runner builds the server, starts it with TLS, and reports all REST plus PostgreSQL-wire TLS/SCRAM handshake tests passing. If the runner cannot be used in the current environment, run the CI compatibility-smoke workflow equivalent and record the result rather than claiming it passed locally.

## 6. Verification gates before calling implementation ready

- [ ] Focused `PgWireAuthorization*` tests pass.
- [ ] Adjacent RLS, SQLSTATE, session, binary protocol, TLS/auth/SCRAM, and grant tests pass.
- [ ] Full server integration suite passes with the CI filter.
- [ ] Compatibility smoke passes.
- [ ] Coverage floor and new-lines coverage expectation are checked per repository policy.
- [ ] SonarCloud quality gate and new-code conditions are reviewed and green before commit-ready; no open vulnerability or unreviewed hotspot is introduced.
- [ ] `docs/CHANGELOG.md` records the user-visible authorization behavior change.
- [ ] No secrets, parameter values, or sensitive SQL are added to logs or fixtures.

## Manual wire checks (optional diagnosis)

Use a TLS-capable PostgreSQL client (for example Npgsql with `SslMode=Require` and a configured test user) or the existing `BinaryProtocolTestClient` conversation helper. For timing-sensitive checks, use the byte-level helper so Parse, Bind, Describe, and Execute can be observed separately. Connect as `reader`, `writer`, and `admin` test users configured by the test fixture; do not use production credentials.
