# Feature Specification: Owner decisions (single-file format extensions and compatibility defaults)

**Feature Branch**: `[009-owner-decisions]`

**Created**: 2026-11-30

**Status**: **Decisions taken 2026-11-30 — D1=A, D2=A, D3=B delivered; D4=C delivered (the engine already had it; the record's earlier BLOCKED verdict was corrected).** Evidence source: `docs/sharpcoredb-known-issues.md` (§6, §10, §11) and `docs/PROJECT_STATUS.md` › Roadmap.

## Decision record (2026-11-30)

| Decision | Answer | Outcome |
|---|---|---|
| D1 — single-file PK uniqueness + composite keys | **A** | **Delivered.** Every key column is parsed and persisted (`ColumnFlags.PrimaryKey` on each), a free bit (`ColumnDefinitionEntry.KeyModelledFlag`, bit 6) marks the file as key-modelled, and `SingleFileTable` enforces the key tuple's uniqueness on INSERT / multi-row INSERT / every UPDATE path. A file written before the marker carries zero there and stays unenforced — its key columns were never recorded. `PrimaryKeyIndex` (the storage key) is still the last key column, so existing behaviour is unchanged. The four previously-skipped `PrimaryKeyUniquenessTests` single-file cases now run and pass (duplicate insert, multi-row against existing, duplicate within the statement, after reopen). |
| D2 — single-file `COLLATE` | **A** | **Delivered.** `COLLATE NOCASE` / `RTRIM` is parsed by the single-file DDL, persisted in the free bits 8-11 of the column flags (`ColumnDefinitionEntry.GetCollation`/`SetCollation`), reloaded on reopen, and honoured by the WHERE evaluator (with the compiled ordinal fast path bypassed for such a column) and by ORDER BY (single-file comparer and `SqlOrderBy`). `Locale(…)` stays out of scope (needs a name field). The previously-skipped `SingleTableOrderByTests.OrderBy_ColumnDeclaredNoCase_OnSingleFile_SortsCaseInsensitively` now runs and passes; `SingleFileCollationTests` adds WHERE equality/range and reopen coverage. |
| D3 — `INTEGER` affinity | **B** | **Delivered as the no-decision half, plus two fixes the message depended on.** Int32 stays the default. The batch INSERT literal path used to store a too-large number as **0** — it now throws the same actionable message as the single-statement path; and the single-file DDL used to hardcode `UseSqliteIntegerAffinity: false`, so the opt-in the message names had no effect there — it now reads the config. `IntegerAffinityTests` (3 cases, red→green). |
| D4 — optional Zstandard | **C** (implement now) | **DELIVERED — the engine already had it.** .NET 11 ships in-box Zstandard (`System.IO.Compression.ZstandardStream`; verified in the `11.0.0` ref pack and runtime), and the engine already implements it: `BlockCompressor` has a `BlockCompressionMode.Zstd` path (thread-static `ZstandardEncoder`, pooled destination, stream-based decode) selected by `DatabaseOptions.BlockCompression`, the SCDB **header records the mode** (`ScdbFileHeader.CompressionMode`) and `ValidateHeader` refuses a mismatched open with an actionable message, and `Storage/CompressionLevelTests` pins the round-trip and stream-compatibility. This session fixed two **stale doc claims** — `BlockCompressionMode.Zstd` said "on this runtime, using this mode will throw NotSupportedException" and `BlockFlags.Compressed` said "reserved, always 0 for .scdb" — and added the missing **end-to-end database test** (`SingleFileCompressionTests`: Zstd write → 200-row round-trip after reopen → update → opening with the wrong mode throws the actionable message; plus an encrypted compress-then-encrypt round-trip). **Correction to the record:** an earlier pass marked this BLOCKED on the package rail; that was wrong twice — the availability scan searched for `ZStandard` (the API is `Zstandard`) and the existing compression layer was not checked. No package is needed and no code was blocked. |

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
