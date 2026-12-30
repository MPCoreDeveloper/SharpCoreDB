# Spec 019 — T011 design note: optional numeric PK B-tree span lookup

**Task:** T011 (#1124), epic #1116. **Status:** design-only / **no implementation** — T012 (#1125) did not show the
fair-PK READ target below 1.00x in the paired median (1.04x, range 0.75–1.31, sign test p = 0.45 on the NOISY
box) and the allocation canary is within target; the task's own rule is to close without code unless T012 shows
the target missed. This note exists so a future owner decision can start from evidence, not from an assumed
format change.

## 1. Problem and cost decomposition (what is known)

On a PK point read, the callback path is `Table.FindByPrimaryKey` / `TrySelectIndexedPointLookup` → key
serialization (`value.ToString()` / the SQLite-compatible key formatter) → B-tree lookup/compare → row decode.
T005/T007–T009 evidence (see [`SPEC019_T012_READ_VERDICT.md`](SPEC019_T012_READ_VERDICT.md) §4):

- `db.FindByPrimaryKey` / `Table.FindByPrimaryKey`: **854 B/op** (unchanged by T007–T009; dominated by row
  decode and result dictionary).
- `Table.TrySelectIndexedPointLookup`: 1,446.2 → **942.2 B/op** after the PK-name cache; the remaining gap to
  `FindByPrimaryKey` is index-row projection/deduplication, not key formatting.
- `Table.RecordPrimaryKeySeek`: 504.0 → **0.0 B/op**.
- `db.ExecuteQuery`: 1,872.6 → **1,208.6 B/op** (parser 1,070.2; canary 992 B/op).
- `--readtest` SQL/Direct overhead: 2.12x → 2.15x (unchanged; the loop is name-hash-index SQL with a fresh
  parameter dictionary per call).

The cost of converting a numeric PK to its serialized string was **not** separately isolated in this epic
session; no measurement currently shows it as a meaningful share of READ time. A future QUIET measurement that
misses the target should time key formatting vs B-tree comparison before spending risk on this lever.

## 2. Proposed path (if a future measurement justifies it)

Keep the **on-disk key bytes and ordering byte-identical**. Only the in-memory comparison/search can be typed:

1. In `BTree.cs`, add an internal span comparison helper used by search/lookup that compares the encoded key
   bytes against a stack-allocated caller buffer instead of allocating a `string` per lookup where possible.
2. In `Table.Core`/`Table.CRUD.cs` PK metadata, retain the column's declared type (already known from the schema)
   and route integer/`long` PK parameters through `TryFormatKeyInto(Span<byte>)` (or the existing key-format
   buffer) only if its output is identical to the current `ToString()`-based serializer for every value.
3. Preserve `BTree` public/on-disk behavior and `FormatCompatPolicyTests`/`ReopenRoundTripMatrixTests`; no page
   layout, key encoding, or collation change.

## 3. Semantics that must not change

- **Integer types**: signed `long`/`int`/`short`/`byte`, `ulong`/`uint`, `long.MinValue`/`MaxValue`; negative and
  zero; leading-zero/whitespace input normalization exactly as the current key formatter accepts it.
- **Real / decimal**: invariant formatting, scale/trailing-zero behavior, negative zero, `NaN`/`±Infinity` (must
  match current serialization or fall back to string formatting).
- **DateTime / DateTimeOffset / GUID / byte[] / string**: keep the existing formatter; span path must fall back
  whenever the value is not a proven integer family or the current formatter would use culture/custom formatting.
- **Composite PK**: only the single-column numeric PK fast path; composite keys keep the existing concatenated
  key path.
- **Collation / case sensitivity**: primary-key B-tree ordering is unchanged; string PKs are not part of the span
  path.
- **Parameter types**: a parameter supplied as `string` "42" vs integer 42 must resolve to the same existing row
  semantics as today (or fall back to the current string formatter).
- **NULL / duplicate / concurrent insert**: not touched; uniqueness remains B-tree/PK-authoritative.

## 4. Risks and owner gate

- This is an optimization of the B-tree comparison/serialization path; the dominant allocation is the result row
  (`FindByPrimaryKey` 854 B/op), so the expected gain is in time (ns/lookup), not in allocation.
- Any change to key formatting risks breaking on-disk compatibility/reopen parity; the design must keep the bytes
  identical and fall back on uncertainty.
- **Recommendation:** defer. T012's paired READ ratio was not proven below target and the remaining allocation is
  row decode; re-open only after a QUIET 24-rep run shows READ < 1.00x and a micro-measurement shows key
  formatting is a material share. No code was merged for T011.
