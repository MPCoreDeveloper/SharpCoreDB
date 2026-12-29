# Tasks: PostgreSQL-Wire Role and Database Authorization

**Input**: Design documents from `/specs/018-pgwire-rbac/`

**Prerequisites**: [plan.md](./plan.md), [spec.md](./spec.md), [research.md](./research.md), [data-model.md](./data-model.md), [contracts/postgres-wire-authorization.md](./contracts/postgres-wire-authorization.md), [quickstart.md](./quickstart.md)

**Tests**: Required. This feature has security acceptance criteria and explicit test names in [spec.md](./spec.md); write the failing tests before the corresponding implementation task.

**Organization**: Tasks are grouped by user story so each story has an independently verifiable security slice.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (different files, no dependencies on incomplete tasks)
- **[Story]**: Which user story this task belongs to (US1-US4)
- Include exact file paths in descriptions
- Every task follows `- [x] Txxx [P?] [US?] Description with file path`

## Path Conventions

- Server source: `src/SharpCoreDB.Server.Core/`
- Server integration tests: `tests/SharpCoreDB.Server.IntegrationTests/`
- Feature docs: `specs/018-pgwire-rbac/`
- Documentation: `docs/`

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Establish a clean baseline and extend only the test harness needed to observe simple and extended PostgreSQL-wire messages.

- [x] T001 Verify `master` still contains PR #1088 TLS/auth, PR #1090 SCRAM, and PR #1094 catalog/RLS behavior; record any baseline drift in `specs/018-pgwire-rbac/research.md` before editing server code.
- [x] T002 [P] Extend `tests/SharpCoreDB.Server.IntegrationTests/BinaryProtocolTestClient.cs` with explicit helpers for simple-query messages and separate Parse/Bind/Describe/Execute/Sync steps, including reading ErrorResponse SQLSTATE and ReadyForQuery status.
- [x] T003 [P] Extend `tests/SharpCoreDB.Server.IntegrationTests/TestServerFixture.cs` with an opt-in grant-aware fixture path that wires `DatabaseGrantsRepository` and `DatabaseAuthorizationService` into `CreateBinaryProtocolHandler()` and exposes grants for setup/assertions.

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Build the pure statement classifier and the canonical role/tenant/grant authorization decision before applying the execution boundary to user stories.

**CRITICAL**: No user story implementation can be considered complete until this phase is complete.

- [x] T004 Create the internal statement capability model and token-based classifier in `src/SharpCoreDB.Server.Core/Security/PgWireStatementClassifier.cs`, reusing `PgWireSql`, `PgPolicySql`, and `PgWireTransaction` parsing/tokenisation rather than raw substring matching.
- [x] T005 Create classifier tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireStatementClassifierTests.cs` for reads, DML, DDL, policy administration, row-locking forms, `nextval`/`setval`, CTEs, `RETURNING`, `SELECT INTO`, `EXPLAIN ANALYZE`, transaction/session control, comments/literals, and conservative unknown-statement handling.
- [x] T006 Create the internal authorizer in `src/SharpCoreDB.Server.Core/Security/PgWireStatementAuthorizer.cs` that combines session role, authenticated principal, tenant/database scope, and database grants, returning a fail-closed `42501` decision with a safe operation label.
- [x] T007 Add one canonical grant-decision operation in `src/SharpCoreDB.Server.Core/Security/DatabaseGrantsModel.cs` implementing the opt-in active-grant rule, Admin grant override, expiry/revocation handling, and fail-closed repository errors so callers cannot race separate "any grants" and permission checks.
- [x] T008 Retain the authenticated principal/authorization context on `ClientSession` through `src/SharpCoreDB.Server.Core/SessionManager.cs` so statement-time checks use the session identity, tenant, and database rather than client-supplied values.
- [x] T009 [P] Create authorizer decision-unit/integration tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationDecisionTests.cs` covering role requirements, grantless role-governed users, active grants, Admin grants, revocation, missing principal, and fail-closed errors.
- [x] T010 Add structured denial logging in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` and the authorizer path using user, tenant, database, protocol, operation, and required permission only; ensure no credentials or bound parameter values are logged.
- [x] T011 Run the classifier and authorizer decision tests red-first using `tests/SharpCoreDB.Server.IntegrationTests/PgWireStatementClassifierTests.cs` and `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationDecisionTests.cs`, then confirm the foundational checkpoint before proceeding to user-story integration.

**Checkpoint**: Statement capabilities and authorization decisions are independently tested; no execution path has yet been declared complete.

---

## Phase 3: User Story 1 - A Reader cannot change data or database state (Priority: P1) MVP

**Goal**: Every Reader read/write path on simple and extended protocols is authorized before execution, including Describe metadata execution, policy statements, sequence functions, row locks, and batch preflight.

**Independent Test**: Connect as Reader, run the complete Reader write/state matrix on both wire flows, verify `42501` and unchanged rows, schema, sequences, locks, policies, and transaction state.

### Tests for User Story 1 (write first; verify they fail before implementation)

- [x] T012 [US1] Add Reader simple-query and extended-protocol denial tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationReaderTests.cs` for INSERT/UPDATE/DELETE/RETURNING, CTE writes, SELECT INTO, DDL/TRUNCATE, row locks, `nextval`/`setval`, and policy administration.
- [x] T013 [US1] Add `PgWireAuthorizationStateTests.cs` before/after probes in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationStateTests.cs` for rows, schema, sequence values, row locks, advisory locks, policy repository/engine state, and transaction status after Reader denials on both storage layouts.
- [x] T014 [US1] Add batch-preflight tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationReaderTests.cs` proving an allowed earlier statement followed by a denied statement leaves no data or sequence side effect.
- [x] T015 [US1] Add Describe side-effect tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationReaderTests.cs` proving a denied locking SELECT takes no row lock and a denied `nextval`/`setval` SELECT does not change sequence state before Execute.

### Implementation for User Story 1

- [x] T016 [US1] Add the authorization gate at the top of the simple-query/statement execution branches in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs`, before transaction-control, session/policy, catalog, row-lock, or engine execution.
- [x] T017 [US1] Preflight every statement of a multi-statement simple query in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` before executing the first statement; on any denial return `42501`, run none, and preserve existing rollback/ReadyForQuery behavior.
- [x] T018 [US1] Apply authorization to extended Parse, Describe, and Execute branches in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs`; ensure a denied statement is not stored as an executable portal and Describe never executes a denied query.
- [x] T019 [US1] Gate `TryRunPolicyStatementAsync` and session-statement interception in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` so Reader policy changes cannot reach the repository or engine, while reader-required session settings such as `app.tenant` remain usable.
- [x] T020 [US1] Enforce `42501` denial precedence before the existing `25006` read-only transaction check in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs`, keeping `25006` for an authorized Writer in an explicit read-only transaction.
- [x] T021 [US1] Run the Reader/state focused tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationReaderTests.cs` and `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationStateTests.cs`; verify the MVP checkpoint that Reader cannot mutate state on either wire path and permitted reads still work.

**Checkpoint**: User Story 1 is independently functional and testable; Reader write/state confinement is complete.

---

## Phase 4: User Story 2 - A Writer can change data but cannot perform administrative operations (Priority: P2)

**Goal**: Writer DML and sequence operations succeed when allowed, while Admin-only schema, policy, and administrative operations return `42501` without state changes.

**Independent Test**: Connect as Writer, verify permitted DML/sequence behavior on both wire paths and verify DDL/policy/admin denials leave schema and policies unchanged.

### Tests for User Story 2 (write first)

- [x] T022 [US2] Add Writer tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationWriterTests.cs` for allowed INSERT/UPDATE/DELETE and sequence functions on simple and extended paths.
- [x] T023 [US2] Add Writer denial tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationWriterTests.cs` for CREATE/ALTER/DROP/TRUNCATE, CREATE/DROP POLICY, row-security administration, and other Admin-only surfaces, including schema/policy unchanged probes.

### Implementation for User Story 2

- [x] T024 [US2] Ensure `PgWireStatementAuthorizer.cs` and `PgWireStatementClassifier.cs` enforce the Writer role boundary and required database permissions for every Writer operation class, including denial of DDL/policy administration.
- [x] T025 [US2] Audit the simple and extended `BinaryProtocolHandler.cs` paths against the Writer matrix and add any missing gate calls or capability mappings discovered by the new tests.
- [x] T026 [US2] Run `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationWriterTests.cs` and adjacent sequence/DDL regression tests; confirm allowed Writer DML and denied Admin-only operations behave identically on both wire paths.

**Checkpoint**: User Story 2 is independently functional and testable; Writer cannot cross into Admin-only operations.

---

## Phase 5: User Story 3 - Database grants and tenant scope constrain wire sessions (Priority: P3)

**Goal**: Active grants, tenant/database scope, and mid-session revocation take effect on both wire paths consistently with the server's other protocols.

**Independent Test**: With grant-scoped principals, verify missing-Select, Select-only-Insert, Admin-grant, grantless-role, tenant-denied, and revoked-grant scenarios on simple and extended paths.

### Tests for User Story 3 (write first)

- [x] T027 [US3] Add grant/tenant tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationGrantTests.cs` for missing Select, Select-only Writer insert denial, Admin grant override, grantless role-governed access, and tenant-scope denial.
- [x] T028 [US3] Add mid-session revocation tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationGrantTests.cs` where an extended portal is parsed/described before revocation and Execute is denied with `42501` and no side effect.
- [x] T029 [US3] Add catalog authorization tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationGrantTests.cs` proving Select grants apply to catalog queries and the #1094 protected-table RLS refusal remains `42501`.

### Implementation for User Story 3

- [x] T030 [US3] Wire the canonical grant decision from `src/SharpCoreDB.Server.Core/Security/DatabaseGrantsModel.cs` into `PgWireStatementAuthorizer.cs` and apply it to statement-time checks for both simple and extended paths in `BinaryProtocolHandler.cs`.
- [x] T031 [US3] Update the binary startup CONNECT check in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` to use the same opt-in grant rule, preserving grantless role-governed connections while denying grant-scoped users without matching Connect grants.
- [x] T032 [US3] Route duplicate grant-opt-in checks in `src/SharpCoreDB.Server.Core/Grpc/GrpcAuthorizationInterceptor.cs`, `src/SharpCoreDB.Server/DatabaseController.cs`, and `src/SharpCoreDB.Server.Core/SessionManager.cs` through the canonical decision helper where needed so role/grant semantics remain identical across protocols; keep non-binary protocol tests green.
- [x] T033 [US3] Run `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationGrantTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/SessionGrantEnforcementTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/CrossProtocolGrantsEnforcementTests.cs`, and `tests/SharpCoreDB.Server.IntegrationTests/PgWireRowLevelSecurityTests.cs`; verify grant-contract consistency and revocation before execution.

**Checkpoint**: User Story 3 is independently functional and testable; binary authorization is consistent with role, tenant, and grant scope.

---

## Phase 6: User Story 4 - Admin access and protocol metadata remain truthful (Priority: P4)

**Goal**: Configured Admin sessions retain allowed data, schema, sequence, and policy operations, while `is_superuser` and `session_authorization` report truthful role identity.

**Independent Test**: Connect as Admin and exercise allowed operations on both paths; connect as Reader/Writer/Admin and compare startup/SHOW superuser metadata.

### Tests for User Story 4 (write first)

- [x] T034 [US4] Add Admin operation tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationAdminTests.cs` for DML, DDL, sequence mutation, and policy administration on simple and extended paths, plus an active restrictive-grant case showing the canonical grant rule is applied.
- [x] T035 [US4] Add metadata tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationAdminTests.cs` and/or `tests/SharpCoreDB.Server.IntegrationTests/BinaryProtocolHandshakeTests.cs` proving Reader/Writer `is_superuser=off`, Admin `is_superuser=on`, and `session_authorization` equals the authenticated user.

### Implementation for User Story 4

- [x] T036 [US4] Make `is_superuser` role-dependent in `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` and `src/SharpCoreDB.Server.Core/PgWireSessionSettings.cs` so startup status and `SHOW is_superuser` agree, while `session_authorization` remains the authenticated user.
- [x] T037 [US4] Verify Admin policy/schema/sequence operations pass the authorization gate before side effects in `BinaryProtocolHandler.cs`; run Admin tests and confirm existing non-admin denials remain unchanged.

**Checkpoint**: User Story 4 is independently functional and testable; Admin access and metadata are truthful and consistent.

---

## Phase 7: Polish & Cross-Cutting Concerns

**Purpose**: Documentation, full validation, quality gates, and evidence required before calling the implementation ready.

- [x] T038 [P] Update `docs/CHANGELOG.md` with the user-visible security behavior change: PostgreSQL-wire sessions enforce configured role, database grants, tenant scope, `42501` denials without side effects, and truthful `is_superuser` metadata.
- [x] T039 Update `specs/018-pgwire-rbac/spec.md` acceptance/state checklists only after successful validation, recording which tests prove each invariant and reference row.
- [x] T040 Build `tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj -c Release -f net11.0` and resolve any new build errors or authorization-related warnings.
- [x] T041 Run focused `PgWireAuthorization*` and `PgWireStatementClassifier*` tests through `tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe` and fix all failures before broadening the run.
- [x] T042 Run adjacent regression tests in `tests/SharpCoreDB.Server.IntegrationTests/PgWireRowLevelSecurityTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/PgWireSqlStateTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/PgWireSessionLifecycleTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/BinaryProtocolHandshakeTests.cs`, `tests/SharpCoreDB.Server.IntegrationTests/AuthenticationTests.cs`, and grant tests through the test executable.
- [x] T043 Run the full `tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj` suite with `Category!=Debug&Category!=Manual&Category!=Performance` and record pass/fail counts.
- [x] T044 Run the compatibility smoke flow in `tests/CompatibilitySmoke/run-smoke.ps1` (or the CI workflow equivalent in `.github/workflows/compatibility-smoke.yml`) and record TLS/REST/PostgreSQL-wire smoke results.
- [x] T045 Run `tools/measure-coverage.ps1` with `-Floor 0.18 -Filter "Category!=Debug&Category!=Manual&Category!=Performance&Category!=Allocation"` and verify the 18% floor and the 50% new-lines expectation from `tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj`.
- [ ] T046 Review the SonarCloud quality gate, new-code issues, vulnerabilities, and hotspots for the feature branch/PR against `.clinerules/40-definition-of-done.md`; fix all gate or security findings without weakening authorization guarantees.
- [x] T047 Update `specs/018-pgwire-rbac/tasks.md` checkboxes and record validation evidence; leave issue #1089 open until the reporter's case is re-run, regression tests exist, and policy allows closure.

**Validation note (2026-12-29)**: 63 focused authorization/classifier tests passed; 1,146 CI-filtered server integration tests passed; CI solution build succeeded; compatibility smoke passed 8/8; instrumented server coverage measured 42.5% product-line coverage with 90.0% on `PgWireStatementClassifier` and 92.4% on `PgWireStatementAuthorizer`. T046 remains pending until the branch is pushed and the SonarCloud branch/PR gate can be read.

---

## Dependencies & Execution Order

### Phase Dependencies

- **Setup (Phase 1)**: No dependencies; starts immediately.
- **Foundational (Phase 2)**: Depends on Setup tasks T001-T003; blocks all user stories.
- **User Stories (Phases 3-6)**: Depend on Phase 2. US1 is the MVP; US2-US4 can proceed after the foundational gate but should be implemented in priority order for incremental validation.
- **Polish (Phase 7)**: Depends on all requested user stories and tests.

### User Story Dependencies

- **US1 (P1)**: Depends on T004-T011; no dependency on US2-US4 implementation.
- **US2 (P2)**: Depends on the shared classifier/authorizer foundation; its tests also exercise the US1 gate on simple/extended paths.
- **US3 (P3)**: Depends on the canonical grant operation T007 and authorizer T006; its tests require the gate from US1 to be in place.
- **US4 (P4)**: Depends on foundational authorizer and the US1 execution gate; metadata tasks T036 are independent of US2/US3 tests.

### Within Each User Story

- Tests MUST be written and fail before the corresponding implementation task.
- Classifier/authorizer foundation precedes protocol-branch wiring.
- Deny-before-execution and state probes precede declaring a story complete.
- Run the story's focused tests and checkpoint before moving on.

### Parallel Opportunities

- T002 and T003 can run in parallel with T001 once baseline inspection is complete.
- T005 (classifier tests) can be prepared in parallel with T007 (grant decision) while T004/T006 are underway, provided they target different files.
- T022/T023 (Writer tests), T027/T028/T029 (Grant tests), and T034/T035 (Admin tests) can be authored in parallel after the foundational checkpoint because they use separate test files.
- T038 (`docs/CHANGELOG.md`) can be drafted while T040-T046 validation runs, then finalized with actual behavior/evidence.

## Parallel Example: User Stories 2-4 Tests

```text
Task T022/T023: Writer authorization tests in tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationWriterTests.cs
Task T027/T028/T029: Grant/tenant/revocation tests in tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationGrantTests.cs
Task T034/T035: Admin/metadata tests in tests/SharpCoreDB.Server.IntegrationTests/PgWireAuthorizationAdminTests.cs
```

These touch separate files and can be developed in parallel after the foundational classifier/authorizer tests pass. Implementation tasks that touch `BinaryProtocolHandler.cs` or `PgWireStatementAuthorizer.cs` must be sequenced to avoid conflicting edits.

## Implementation Strategy

### MVP First (User Story 1)

1. Complete Setup (T001-T003) and Foundational tasks (T004-T011).
2. Complete US1 tests and implementation (T012-T021).
3. Stop and validate the Reader MVP on both wire paths and state probes.
4. Only then proceed to Writer, grants, Admin/metadata, and Polish.

### Incremental Delivery

- Foundation: classifier + authorizer + canonical grant decision.
- US1: Reader cannot mutate data/state; permitted reads still work.
- US2: Writer DML/sequence boundaries and Admin-only denials.
- US3: Grant/tenant/revocation consistency across wire paths.
- US4: Admin retention and truthful protocol metadata.
- Polish: changelog, full suites, smoke, coverage, Sonar, evidence.

## Notes

- `[P]` means different files and no dependency on an incomplete task; do not mark two tasks parallel if both edit `BinaryProtocolHandler.cs`.
- Never weaken TLS, authentication, encryption, RLS, or SQL compatibility to make a test pass.
- Keep `tests/SharpCoreDB.Server.IntegrationTests` on xUnit v3 and run through the MTP executable, not `dotnet test`.
- Existing unrelated build warnings (roughly 299 on a clean build) are out of scope; new authorization/test failures and newly introduced warnings caused by this change are in scope.
