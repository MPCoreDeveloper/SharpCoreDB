# Feature Specification: Native AOT warning cleanup

**Feature Branch**: `[007-native-aot-cleanup]`

**Created**: 2026-11-30

**Status**: Plan approved (roadmap item, `docs/PROJECT_STATUS.md` › Roadmap / TODO).

## Why

`tools/SharpCoreDB.AotSmoke` publishes and runs (exit 0), but the trim/AOT analyzers still warn on
reflection that a Native AOT publish cannot see: the B-tree factory resolves its implementation with
`GetMethod`/`Activator.CreateInstance`, and `.scdb`/`ParseVectorValue` JSON goes through reflection-based
`System.Text.Json`. Those warnings are the roadmap item; removing them removes the runtime dependency on
reflection metadata (smaller AOT binary, no trimming surprises).

## User Stories

### US1 - Interface-based B-tree factory (P1)

Replace the reflection lookup with a typed factory (an interface with a static/registered implementation),
so the B-tree type is resolved without `GetMethod`/`Activator.CreateInstance`.

**Independent test**: the AOT smoke still publishes and runs; the B-tree tests stay green; the reflection
sites are gone (grep-provable).

### US2 - Source-generated JSON (P2)

Add `JsonSerializerContext` source generation for the `.scdb` metadata DTOs and `ParseVectorValue`, and
route serialization through it.

**Independent test**: a round-trip test per DTO; the AOT smoke green.

## Requirements

- **FR-001**: No behaviour change: the same B-tree implementation is resolved, and the same JSON shape is produced.
- **FR-002**: The AOT smoke keeps publishing (exit 0) and the warning set for the changed types shrinks.
- **FR-003**: Core suite + canaries green.

## Success Criteria

- **SC-001**: AOT smoke publish+run exit 0; the touched types emit no IL2xxx/IL3xxx warnings.
- **SC-002**: Round-trip tests for every source-generated DTO; wider core suite green.
- **SC-003**: No package/version change (§VI).

## Assumptions

- This is a quality/AOT-readiness item, not a wall-clock one: no perf ratio is claimed.
