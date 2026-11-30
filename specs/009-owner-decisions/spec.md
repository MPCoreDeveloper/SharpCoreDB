# Feature Specification: Owner decisions (single-file format extensions and compatibility defaults)

**Feature Branch**: `[009-owner-decisions]`

**Created**: 2026-11-30

**Status**: Decision notes — **no code lands without an owner decision**. Evidence source:
`docs/sharpcoredb-known-issues.md` (§6, §10, §11) and `docs/PROJECT_STATUS.md` › Roadmap.

## Why

Four remaining items are not engineering tasks but **decisions**: each changes an on-disk format extension
or a compatibility default. The evidence and the exact trade-offs are written down here so a decision can be
made once, without re-deriving it.

## D1 — Single-file PRIMARY KEY uniqueness and composite keys (§11, 🔴)

- **State**: directory storage enforces composite keys (a table-level `PRIMARY KEY (a, b)` is a UNIQUE over
  its columns, the row id stays the storage key) for new tables. Single-file storage enforces **no** PK
  uniqueness, because its format persists `ColumnFlags.PrimaryKey` on one column only, so a file cannot tell
  a single-column key from a composite key that lost its other columns.
- **Decision needed**: model composite keys (persist `PrimaryKey` on every key column; enforce the tuple's
  uniqueness), then switch on single-column uniqueness for single-file. Files written before cannot recover
  the lost key columns and would stay unenforced.
- **Hazard**: enforcing single-column uniqueness before composite keys are modelled makes existing EF Core
  single-file databases with composite keys reject legitimate inserts after an upgrade
  (`CompleteExampleIntegrationTests.CompositeKey_*` showed exactly this when it was tried).
- **Evidence rails**: skipped single-file cases in `PrimaryKeyUniquenessTests`.

## D2 — Single-file ignores a column's declared `COLLATE` (§10, 🟡)

- **State**: `CREATE TABLE t (name TEXT COLLATE NOCASE)` behaves as BINARY on single-file storage; directory
  storage honours it. Three gaps: the single-file DDL parser does not read `COLLATE`; `ColumnDefinitionEntry`
  (48 bytes) has no collation field; `SingleFileTable.EvaluateSingleCondition` has no collation support.
- **Decision needed**: claim bits 8–11 of `ColumnDefinitionEntry.Flags` for `CollationType` (a file written
  before reads 0 = BINARY, i.e. today's behaviour) — an on-disk format extension that
  `docs/manual/upgrade-and-downgrade.md` permits (old files keep working; downgrade is already unsupported).
  A `Locale(…)` collation would still need a name field.
- **Evidence rails**: skipped `SingleTableOrderByTests.OrderBy_ColumnDeclaredNoCase_OnSingleFile_SortsCaseInsensitively`.

## D3 — `INTEGER` column affinity (§6, 🟡)

- **State**: `INTEGER` maps to `DataType.Integer` (Int32), not SQLite's 64-bit `INTEGER`, so
  `DateTime.UtcNow.Ticks` (~6.4e17) overflows. The SQLite behaviour is available opt-in via
  `DatabaseConfig.UseSqliteIntegerAffinity` for newly created/added columns.
- **Decision needed**: flip the default (SQLite compatibility — the constitution makes SQLite a floor) or keep
  Int32 for backward compatibility. A default flip changes the CLR type consumers read back; existing columns
  keep the type recorded in their metadata either way.
- **Low-risk intermediate (no decision needed)**: improve the overflow error message to name the column, the
  value and `BIGINT` / `UseSqliteIntegerAffinity` as the fixes.

## D4 — Optional Zstandard compression (roadmap, C# 15 item)

- **Decision needed**: an opt-in, per-file compression layer. It is a **format change** (magic-header versioned
  upgrade, `PersistenceConstants`/`PageHeader` version bump, migration path, downgrade story) and must stay
  optional (new features stay optional, §VI). No code before the format/upgrade plan is accepted.

## Requirements for all four

- **FR-001**: No implementation lands without an explicit owner decision recorded in the worklog.
- **FR-002**: Each decision, when made, ships with the magic-header/skipped-test rails its note names.
- **FR-003**: D3's error-message improvement may ship without a decision (it changes no default).

## Success Criteria

- **SC-001**: Each decision is recorded with its evidence and outcome; the skipped tests are either enabled or
  stay skipped with the recorded reason.
