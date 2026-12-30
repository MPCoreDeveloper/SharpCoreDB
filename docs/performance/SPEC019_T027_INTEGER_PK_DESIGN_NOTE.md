# Spec 019 T027 — Design note: integer PK B-tree / rowid-like key

Issue: #1140 (epic #1116, User Story 6). Date: 2026-12-30.
Status: **DESIGN ONLY — OWNER DECISION REQUIRED. No `src/` or `tests/` changes were made for this note.**

Related: T011 PK span design note (`SPEC019_T011_PK_SPAN_DESIGN_NOTE.md`), T012 READ verdict
(`SPEC019_T012_READ_VERDICT.md`), T017 INSERT verdict (`SPEC019_T017_INSERT_VERDICT.md`), T021 UPDATE/DELETE verdict
(`SPEC019_T021_UPDATE_DELETE_VERDICT.md`), `docs/benchmarks/ARM64_X2_ELITE_2026-12-30.md`,
`docs/performance/SQLITE_PERFORMANCE_IMPROVEMENT_RESEARCH_2026-12-30.md`, `docs/performance/CRUD_PARITY_PLAN.md`,
format tests `FormatCompatPolicyTests` and `ReopenRoundTripMatrixTests`.

## 1. Problem statement and measured evidence

SharpCoreDB's `INTEGER PRIMARY KEY` is a serialized-key B-tree entry (`DataStructures/BTree.cs`,
`Table.Indexing.cs`, `Table.CRUD.cs` PK lookup/update/delete paths). SQLite's `INTEGER PRIMARY KEY` is the rowid
itself: the table is a B-tree keyed by the integer and an update/delete edits the page in place. On the fair-PK ARM64
shape (encrypted product default, AppendOnly/fixed-width engine):

- T012 READ (16 paired reps, NOISY box): READ **1.04x (0.75–1.31, p=0.45 undecided)** vs SQLite; `--readtest`
  SQL/Direct gap 2.15x; `ReadPathAllocationTests` 1,208.6 → 992.0 B/op after T007–T009. Read is not a clear SQLite
  deficit on the fair-PK arm after the low-risk cuts.
- T017 INSERT (24 paired reps): INSERT **1.31x (1.02–1.49, p=1.19e-7, 24/24 positive)** vs SQLite; engine at-rest
  allocation 621 → 536 B/row. The target ≥1.15x is provisionally met without a rowid key model.
- T021 UPDATE/DELETE (24 paired reps): UPDATE **1.44x (0.46–2.45, 18/24, p=0.023)** and DELETE **1.95x
  (0.32–3.37, 23/24)** vs SQLite; wide slow-tail ranges; `--pk-ab` adjacent runs showed UPDATE 1.11x/DELETE 0.58x
  (T019) and 0.76x/0.51x (T018) — the honest noise envelope.
- T018 showed the second `db.Flush()` costs 0.0 ms (`db-flush`/`wal-flush`); commit, row-locate and engine-write
  carry the remaining write cost; the at-rest tax is 1.2–1.9x on the same shape.
- The current PK B-tree already uses `HashIndex` removal routing for PK point lookups (T013), PK-name cache (T007),
  and fixed-width in-place update/delete fast paths (T019/T021). The remaining gap to SQLite on UPDATE/DELETE is
  mostly page/edit and encryption work, not PK string formatting alone.

**Headroom estimate:** a rowid-like integer key could remove serialized-key compare/encode work in the B-tree and
enable direct rowid-to-offset mapping for append-only tables, worth a plausible **0–15% on fair-PK UPDATE/DELETE**
and small READ/INSERT gains, with high uncertainty because the measured T012/T017/T021 cells are already at or above
SQLite (provisionally) and the noise envelope of this box is wide. It is not justified as an emergency fix and should
only be pursued if the owner wants the structural headroom for future random-key/int-PK workloads.

## 2. Proposed model (if approved)

1. **Opt-in table option, not a default change:** a table declared with a new option (e.g. `INTEGER PRIMARY KEY`
   rowid-alias table hint or an engine/config table option) would store rows in a rowid-keyed layout; existing tables
   keep the serialized-key B-tree and the fixed-width default stays unchanged.
2. **SQL semantics (SQLite floor):**
   - `INTEGER PRIMARY KEY` column aliases the hidden rowid (`_rowid`, `rowid`, `oid` aliases where SQLite accepts
     them); inserting NULL/omitted assigns the next unused integer (max+1 semantics compatible with SQLite's
     `AUTOINCREMENT` difference documented explicitly).
   - Updates to the integer PK update the key; deleting a row frees its key; indexes and foreign-key checks behave
     as today.
   - Composite PKs, non-integer PKs (`TEXT`, `GUID`, `ULID`, `REAL`), `WITHOUT ROWID` (not supported today), triggers
     and generated columns keep the existing serialized-key path (fallback, no semantic change).
3. **Key encoding:** store the integer key as an 8-byte big-endian signed value in the B-tree key (or direct rowid
   slot map) with a layout version tag; the current B-tree string-key encoding remains for non-integer keys.
4. **Storage layout:** append-only/columnar layout stores a rowid → physical-offset table (or B-tree leaf payload);
   PageBased would need its own page layout. No change to record payload encoding except the PK column representation
   if chosen; format version bump required for the new table layout.

## 3. On-disk format, compatibility, migration, rollback

- **Format version:** any new rowid table layout is a new on-disk table-format version; a database containing one
  must record the version in the catalog/header. Older readers must refuse or read-only fallback — owner decision.
- **Migration:** existing tables are never rewritten in place automatically. Migration would be an explicit
  `ALTER TABLE ...`/export-reimport or copy-on-write table rebuild (new file/segment, fsync, atomic catalog swap),
  with rollback keeping the old version until swap completes. `ReopenRoundTripMatrixTests`, `FormatCompatPolicyTests`,
  `SingleFileDirectoryParityTests` and the crash-consistency matrix must be extended first.
- **Fixed-width layout:** the fixed-width default is unchanged; if rowid tables use fixed-width records, the existing
  fixed-width layout stays the default for PK tables and no measured −24% regression is reintroduced.
- **Encryption/durability:** unchanged (AES-256-GCM per record, WAL/reopen semantics); the rowid key map must be
  rebuilt from the data file on reopen like the current PK B-tree, and deferred-delete tombstones must remain
  correct.

## 4. Implementation phases, cost, risk

| Phase | Work | Cost | Risk |
|---|---|---|---|
| 0 | Owner go/no-go on format-version change and table option | decision | — |
| 1 | SQL planner/AST flags for rowid alias; hidden `rowid`/`_rowid` aliases; UNIQUE/composite fallback detection | M | parser parity regressions (SQLite corpus) |
| 2 | New rowid B-tree/key codec + catalog format version + reopen/rebuild | L | format break; migration/rollback test surface |
| 3 | Route point READ/UPDATE/DELETE/INSERT through rowid path; deferred delete and fixed-width in-place interactions | L | stale index/tombstone bugs, concurrency |
| 4 | Paired benchmark (`--pk-default` fair-PK 24 reps, `--readtest`, `--pk-ab`) + full parity/oracle/reopen matrix | M | noisy box; must keep old paths green |

Expected payoff is small relative to the regression surface; recommendation: **do not start implementation without
explicit owner approval and a target workload that needs it** (for example a new table option requested by users).
T011's low-risk PK span comparison was measured and not needed (T012 READ met the gate/canary path); this rowid note
is the structural alternative, not a committed task.

## 5. Test plan (if approved)

- SQLite sequence/oracle parity for `rowid`, `_rowid`, `INTEGER PRIMARY KEY` insertion/NULL assignment/update/delete,
  `AUTOINCREMENT`, conflict handling, foreign keys and triggers; existing `SqliteSequenceOracleTests` statements.
- `ReopenRoundTripMatrixTests` (directory, single-file, fixed-width, encrypted, plaintext, at-rest), format-version
  refusal/migration/rollback tests, `FormatCompatPolicyTests`.
- Deferred-delete encrypted proof (`FixedWidthBulkDeleteEncryptedProofTests`), concurrent multi-writer open/reopen,
  crash/truncation recovery, compaction.
- Paired performance protocol: `--pk-default` 24 reps, `--pk` context, `--readtest`, `--mixed`; quote paired medians,
  ranges, sign counts and p-values; never compare absolute ops/s across sessions.

## 6. Owner decision questions

1. Approve a **new on-disk table format-version / rowid-table option** (visible catalog change) or keep the current
   serialized-key B-tree only?
2. If approved, should it be a table-level option (e.g. `WITH ROWID`/`INTEGER PRIMARY KEY` hint) or a database
   config default? (No default change is proposed here.)
3. What migration policy is required for existing `.scdb`/directory databases: refuse, read-only fallback, explicit
   copy/rebuild, or automatic? Is a format-version bump acceptable?
4. Which workload justifies the implementation (random integer PK writes? SQLite-rowid compatibility?)? Without one,
   the recommendation is to close this as **design-complete, no implementation**.
