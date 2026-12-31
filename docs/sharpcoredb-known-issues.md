# SharpCoreDB historical issue report (ServiceMq.SharpCoreDb provider)

This document is the historical record of bugs and limitations found while building the `ServiceMq.SharpCoreDb`
provider against **SharpCoreDB NuGet 1.9.3**. Every item below is fixed or resolved by an explicit opt-in; no
item from this report is an open known issue. Current work is tracked in the
SharpCoreDB repository: <https://github.com/MPCoreDeveloper/SharpCoreDB/issues>

> **Audit status (2026-12-31):** every item below was re-checked after the #1168–#1222 fix sweep.
> Items 1–5 and 7–13 are fixed in the engine (or resolved by the documented opt-in); item 6 remains
> an intentional default with its `UseSqliteIntegerAffinity` opt-in. Each item carries a `RESOLVED` /
> `STILL TRUE` note naming the file that proves it. The report is kept as the historical record of a
> 1.9.3-era integration — an un-annotated sentence inside an item is that item's original observation,
> not a claim about the current engine.

---

## 1. ✅ FIXED — Table data is NOT encrypted even with `EnableBatchEncryption=true`

> ✅ **RESOLVED (opt-in).** Storage now supports per-record AES-256-GCM at-rest encryption
> behind `DatabaseConfig.EnableAtRestRecordEncryption` — **default `true` since the v2.1 flip
> (2026-09-13)**. This note read "default `false` for full backward compatibility" until
> 2026-09-15, by which point that described no shipped configuration; `NoEncryptMode=true` is the
> documented raw-speed opt-out. The layout is decided **per file**, so existing plaintext
> databases keep theirs and nothing is rewritten behind a caller's back. New table data files
> carry an 8-byte magic header
> (`PersistenceConstants.EncryptedTableMagic`) followed by per-record ciphertext, and all
> read paths (point-reads, full scans, PK index rebuild, compaction) decrypt transparently.
> Legacy plaintext files, empty DDL-created files and `NoEncryptMode=true` presets keep their
> original plaintext layout; mixing is prevented per file. See `Storage.Append.cs`,
> `Storage.ReadWrite.cs`, `IStorage.ReadAllRecords` and `RebuildPrimaryKeyIndexFromDisk`.
>
> **Why it is per file rather than global:** the default page-based/columnar engines used to treat
> `.dat` as plaintext records; rewriting that layout in place would break existing databases and
> older tooling. New files are encrypted by default, existing files keep their layout, and mixing
> is prevented within a file.
>
> **Migration path:** open the legacy DB (no flag) and rewrite/compact each table so the data
> file is regenerated with the header + ciphertext under the flag, then reopen with the flag.

**Location:** `src/SharpCoreDB/Services/Storage.Append.cs`

- `AppendBytes` / `AppendBytesMultiple` (lines 68-168) always write `data` as plaintext to
  the `.dat` file, prefixed only by a 4-byte length header.
- `FlushBufferedAppends` (lines 175-217) calls `FlushBatch()` when
  `enableBatchEncryption && _batchEncryption.HasPendingData`, but throws the result away
  (comment: *"Note: This is a simplified version"*) and then still writes the plaintext
  appends to disk.
- `BeginBatchEncryption` (line 223) is never called from the normal
  `Database.ExecuteSQL` / `ITable.Insert` paths, so `enableBatchEncryption` has **no effect**
  on the payload files in practice.

**Consequence:** With the default `DatabaseConfig.Default` (`NoEncryptMode=false`) the
`*.dat` table files are still fully readable — the master-password encryption only protects
`meta.dat` (metadata) and the `.salt` file.

**Workaround in ServiceMq.SharpCoreDb:** the provider encrypts every payload itself with
AES-256-GCM (`Protect`/`Unprotect` in `SharpCoreDbMessageStore.cs`). Verified by a test that
scans every file on disk for plaintext (`SharpCoreDbStore_PayloadIsEncryptedAtRest`).

**Recommendation:** In SharpCoreDB the append path should always go through `AesGcmEncryption`
when `!noEncryption`, and `FlushBufferedAppends` should actually write the encrypted result.

---

## 2. ✅ FIXED — `Table.Insert` throws `ArgumentOutOfRangeException` after reopening a database

> ✅ **RESOLVED (verified 2026-10-10, 2.1.0).** `Database.Core.Load()` now pads *all seven* per-column
> lists to `Columns.Count`, including the two this report found short:
> `DefaultExpressions` and `ColumnCheckExpressions` (the `while (… .Count < table.Columns.Count)`
> block in `src/SharpCoreDB/Database/Core/Database.Core.cs`), alongside `IsAuto`, `IsNotNull`,
> `DefaultValues`, `ColumnCollations` and `ColumnLocaleNames`. Reopening a database and then calling
> `ITable.Insert` no longer indexes a short list, so the provider-side `RepairTableSchemaLists()`
> workaround is no longer needed.

**Location:** `src/SharpCoreDB/Database/Core/Database.Core.cs` → `Load()` (lines 184-428)

- After deserialization, `IsAuto`, `IsNotNull`, `DefaultValues`, and `ColumnCollations` are
  padded to the column count (lines 364-379), but **`DefaultExpressions` and
  `ColumnCheckExpressions` are not**.
- `Table.Insert` (`DataStructures/Table.CRUD.cs`, lines 83-91 and 140-146) indexes
  `this.DefaultExpressions[i]` / `this.ColumnCheckExpressions[i]` without bounds checks →
  `ArgumentOutOfRangeException` when a database is reopened and then an INSERT is performed
  via `ITable.Insert`.

**Workaround in ServiceMq.SharpCoreDb:** `RepairTableSchemaLists()` pads these lists to the
column count.

**Recommendation:** `Database.Load()` should also pad `DefaultExpressions` and
`ColumnCheckExpressions` (exactly like it already does for the other per-column lists).

---

## 3. ✅ FIXED — Single-file (.scdb) mode has a no-op B-tree index

> ✅ **RESOLVED (verified 2026-10-10, 2.1.0).** `SingleFileTable` now keeps a primary-key hash index
> (`_pkIndex`, marked "Issue A1" in `src/SharpCoreDB/SingleFileTable.cs`) built from the PK column, so
> `FindByPrimaryKey` / `UpdateByPrimaryKey` / `DeleteByPrimaryKey` are O(1) point operations in `.scdb`
> mode — directory mode is no longer required for correct point lookups. The `NullIndex` this report
> saw survives only as the interface's no-op default (`Interfaces/ITable.cs`) for implementations that
> declare no index of their own.

**Location:** `src/SharpCoreDB/Interfaces/ITable.cs` (lines 101-107) and
`src/SharpCoreDB/SingleFileTable.cs`

- For single-file tables, `ITable.Index` is a `NullIndex` (no-op): `Search(key)` always
  returns `(false, 0)`.
- `FindByPrimaryKey` on a `SingleFileTable` therefore cannot return what `ITable.Insert`
  wrote via the B-tree — point lookups are unreliable in `.scdb` mode.

**Consequence:** The ServiceMq provider is forced to use directory mode for correct point
operations.

**Recommendation:** Make the single-file PK index functional, or explicitly document that
`FindByPrimaryKey`/`UpdateByPrimaryKey`/`DeleteByPrimaryKey` are not supported in single-file
mode.

---

## 4. ✅ FIXED — No read-after-write consistency without an explicit `Flush()`

> ✅ **RESOLVED in two layers.** (1) 2026-10-10, 2.1.0 — `Database.ExecuteQuery` flushes pending **batch**
> writes before running the query (`src/SharpCoreDB/Database/Execution/Database.Execution.cs`,
> "FIX (Known Issue 4)"), so rows written through `ITable.Insert` / `UpdateByPrimaryKey` are visible to
> `FindByPrimaryKey` / `Select()` without an explicit `db.Flush()`. One asymmetry is deliberate and
> documented in the code: a plain `_metadataDirty` flag is *not* flushed, because SQL `INSERT`s are
> already visible in-memory on the default engine and a blanket metadata flush there costs more than it
> buys. `IDatabase.Flush()` remains the explicit durability boundary.
>
> (2) **2026-11-30 — the storage-provider layer, found by the first `PageBasedAdapter` test ever written.**
> `SingleFileStorageProvider.WriteBlockAsync` only *queues* the bytes for the write-behind worker, and
> `ReadBlockAsync` read the file without draining the queue: a read issued in between saw the zero fill of
> an unwritten region, reported a checksum mismatch and *repaired the registry entry to match the zeros*, so
> the block was lost even to later reads (a `PageBasedAdapter` insert therefore failed with `Page full`).
> `ReadBlockAsync` now flushes pending writes before reading, and the pending-writes flag is cleared only
> when the queue is empty (a write enqueued during a flush was hidden from `HasPendingChanges`, letting
> `FlushAsync` early-return and leave it queued). Pinned by
> `PageBasedAdapterTests.Insert_ThenRead_RoundTripsTheRecord` and `Reopen_SeesThePersistedTableAndItsRecords`;
> see `docs/CHANGELOG.md` `[Unreleased] → Fixed`.

**Location:** `src/SharpCoreDB/Database/Execution/Database.Execution.cs`

- `Database.ExecuteSQL(...)` only flushes before a SELECT when `_metadataDirty ||
  _batchUpdateActive` (line 137), but `Database.ExecuteQuery(...)` (lines 328-335) does
  **not**.
- After an `ITable.Insert` / `UpdateByPrimaryKey`, changes were invisible to
  `ITable.FindByPrimaryKey` / `ITable.Select()` until an explicit `database.Flush()` occurred.

**Workaround in ServiceMq.SharpCoreDb:** flush before every `SelectArea` scan and on mutations via
`db.Flush()`. (The historical write-up named `DurabilityMode.FlushToDisk`; that member does not exist —
`DurabilityMode` is `FullSync` | `Async`, and forcing data to physical disk is what `FullSync` and an
explicit `IDatabase.Flush()` perform.)

**Recommendation:** `ExecuteQuery` should perform the same dirty-flush check as
`ExecuteSQL(SELECT)`.

---

## 5. ✅ FIXED — SQL parameter validation does not match `@`-prefixed keys

> ✅ **RESOLVED (verified 2026-10-10, 2.1.0).** `SqlQueryValidator` normalises keys before comparing:
> `NormalizeKey` strips a leading `@` or `:` (its comment states "a @-prefixed key and an unprefixed key
> with the same name are equivalent"), so `@name`, `:name` and `name` all satisfy a `@name` placeholder.
> The false "Missing parameters for placeholders" / "Unused parameters provided" warnings are gone.

**Location:** `src/SharpCoreDB/Services/SqlQueryValidator.cs` (lines 129-153)

- The validator compares parameter keys **without** the `@` prefix against the `@param`
  placeholders in the SQL. Callers using `@`-prefixed keys get false warnings ("Missing
  parameters for placeholders" and "Unused parameters provided").
- `SqlParser.ResolveParameter` trims the `@` itself (`parameterName.TrimStart('@', ':')`),
  so the runtime accepts both — but the validator is inconsistent with it.

**Workaround in ServiceMq.SharpCoreDb:** pass keys without the `@` prefix (helpers strip it
automatically).

**Recommendation:** Let `SqlQueryValidator` account for the `@` prefix in parameter keys so
its behavior is consistent with `SqlParser.ResolveParameter`.

---

## 6. 🟡 `INTEGER` columns map to Int32 instead of Int64 (opt-in exists for SQLite affinity)

> ⚠️ **STILL TRUE BY DEFAULT, with an opt-in (verified 2026-10-10, 2.1.0).** `INTEGER` →
> `DataType.Integer` (Int32) remains the default, for backward compatibility with existing databases and
> consumer code. The engine now offers the SQLite behaviour explicitly: set
> `DatabaseConfig.UseSqliteIntegerAffinity = true` and `INTEGER` maps to `DataType.Long` (Int64) for
> **newly created or added** columns — existing columns keep the type recorded in their table metadata.
> The option is documented on `DatabaseConfig` in `src/SharpCoreDB/DatabaseConfig.cs`.

**Location:** `src/SharpCoreDB/Services/SqlParser.ParseValue` and the DDL type mapping

- `INTEGER` → `DataType.Integer` (Int32): values larger than `int.MaxValue` (such as
  `DateTime.Ticks`, ~6.4e17) cause `InvalidOperationException: Value was either too large or
  too small for an Int32`.
- `BIGINT`/`LONG` → `DataType.Long` (Int64).

**Consequence:** `DateTime.UtcNow.Ticks` does not fit in an `INTEGER` column.

**Workaround in ServiceMq.SharpCoreDb:** declare `created_ticks`/`modified_ticks`/`length`
as `BIGINT`.

**Recommendation:** Consider mapping `INTEGER` to Int64 (SQLite behavior), or improve the
error message.

---

## 7. ✅ FIXED — A bound string parameter is re-parsed as SQL text, so quotes and backslashes corrupt the row

> ✅ **FIXED (2026-10-26, `master` @ 9461c74e + this change).** Found while building SharpAgent's code-evidence
> index, which writes source text, comments and Windows paths as `TEXT` values. Every reproduction below is now
> a test: `tests/SharpCoreDB.Tests/ParameterLiteralRoundTripTests.cs` (74 cases) failed 32 of 57 before the fix
> and the core suite is **2107 / 0 failed** after it.

### Runnable reproduction

Two files, no test framework, ~40 lines — the whole defect and the whole fix are visible in the console output.
Put them in `artifacts/repro/` (two levels below the repo root, so the `..\..\src` project reference is right) and
run `dotnet run -c Release`.

`Repro.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" />
    <ProjectReference Include="..\..\src\SharpCoreDB\SharpCoreDB.csproj" />
  </ItemGroup>

</Project>
```

`Program.cs`

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;

var services = new ServiceCollection();
services.AddSharpCoreDB();
var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();

var dir = Path.Combine(Path.GetTempPath(), "scdb-issue7-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var db = factory.Create(dir, "pw", isReadOnly: false, config: new DatabaseConfig { NoEncryptMode = true });
db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, head TEXT, val TEXT, tail TEXT)");

// @val sits in the middle of the tuple, so a value that is split at its own comma moves into `tail`.
string[] middle =
[
    "it's fine, really",
    @"a stray \' apostrophe, then a comma",
    @"ends with a backslash \",
    "plain text",
];

for (int i = 0; i < middle.Length; i++)
{
    Try(i + 1, "INSERT INTO t VALUES (@id, 'head', @val, 'tail')", middle[i]);
}

// The empty string as the *last* value: the tuple ends in ''.
Try(99, "INSERT INTO t VALUES (@id, 'head', 'tail', @val)", string.Empty);

void Try(int id, string sql, string value)
{
    Console.WriteLine($"@val = [{value}]");
    try
    {
        db.ExecuteSQL(sql, new Dictionary<string, object?> { ["id"] = id, ["val"] = value });
        var row = db.ExecuteQuery($"SELECT * FROM t WHERE id = {id}")[0];
        Console.WriteLine($"   val={Show(row["val"])} tail={Show(row["tail"])}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"   {ex.GetType().Name}: {ex.Message}");
    }
}

static string Show(object? value) => value is null or DBNull ? "<NULL>" : $"[{value}]";
```

**Before the fix** — `HEAD` `9461c74e`, the tree this report was filed against (output copied from that run; the
`←` notes are annotations, and `Show` prints `<NULL>` for a null so an empty string and a null cannot be confused):

```text
@val = [it's fine, really]
   val=[its fine] tail=[really, tail]                                    ← apostrophe gone, literal split at its comma
@val = [a stray \' apostrophe, then a comma]
   InvalidOperationException: Mismatched parentheses in VALUES clause
@val = [ends with a backslash \]
   InvalidOperationException: Mismatched parentheses in VALUES clause
@val = [plain text]
   val=[plain text] tail=[tail]
@val = []
   val=[tail] tail=<NULL>                                                ← '' dropped: val overwritten, tail set to NULL
```

**After the fix** — same program, same machine, no other change:

```text
@val = [it's fine, really]
   val=[it's fine, really] tail=[tail]
@val = [a stray \' apostrophe, then a comma]
   val=[a stray \' apostrophe, then a comma] tail=[tail]
@val = [ends with a backslash \]
   val=[ends with a backslash \] tail=[tail]
@val = [plain text]
   val=[plain text] tail=[tail]
@val = []
   val=[tail] tail=[]
```

Every line of that program is also a test case in `tests/SharpCoreDB.Tests/ParameterLiteralRoundTripTests.cs`
(74 cases), so the regression cannot come back silently.

**Fix (what changed).** The formatter and the scanners now share **one** escaping convention, defined once in
`src/SharpCoreDB/Services/SqlLiteralScanner.cs` and used by every literal reader on the statement path:

- **The rule is SQL's, and therefore SQLite's:** inside `'…'` a doubled quote is one quote of data and does not
  close the literal, and a backslash is data. A backslash can never be an escape here — it is a legal last
  character of a value (a Windows path), and a scanner that lets it suppress the closing quote cannot represent
  that value in a statement at all.
- **Converted call sites:** `SqlParser.ParseInsertValues` (now purely structural — it returns each element as
  written and `ParseValue` reads the literal), `SqlParser.FindMatchingCloseParen`,
  `SqlInPredicate.SplitTopLevelComma`, all four `PreparedStatement` extractors, `Database.Batch`
  (`ParseValues`, `ParseValuesToArray`, `ParseValueFast`), `SingleFileDatabase.Batch` (`ParseValueList`,
  `TrimQuotes`), `FastSqlLexer.ReadString`, the `TypeConverter` tokenizer, the `WHERE` tokenizer
  (`Table.Scanning.EvaluateWhere` — splitting on spaces truncated *any* quoted value at its first space),
  `Table.QueryHelpers`, `Table.Collation`, `SqlInPredicate`'s IN/tuple value parsing, `SingleFileTable`,
  `WhereClauseAnalyzer`, `SqlParser.PerformanceOptimizations`, `SqlParserExtensions`, `DatabaseExtensions`, and
  the wire protocol's `$n` → `?` translation (`BinaryProtocolHandler`, which needed
  `InternalsVisibleTo("SharpCoreDB.Server.Core")`).
- **`ParseValue` removes exactly one pair of quotes** and collapses the doubling. The old `while`-strip removed
  every edge quote, so a parameter holding `'` stored an empty string; and it left `''` in place, so `'it''s'`
  reached storage as `it''s`.
- **A quoted empty literal is a value.** `(1, '')` stores an empty string, as SQLite does; only a literally
  absent element is dropped. A *trailing* `''` used to become `NULL`, which made an empty string impossible to
  round-trip.
- **`UPDATE … SET col = @v` splits at the first `=`**, not at every `=`: a value containing `=` (a query string,
  a source line) silently dropped the whole assignment before.
- **Safety net (recommendation 1):** a VALUES tuple that produces more values than the statement can consume now
  throws **before any row is written**, naming the table, the tuple index, both counts and the column list,
  instead of shifting values into the neighbouring column.
- **Two latent test bugs surfaced:** `EncryptionCoverageTests` and `WritePathProfilerTests` interpolated
  `{i * 0.5}` straight into SQL, which renders `0,5` on a comma-decimal machine and is a **four**-value tuple.
  The old parser silently dropped the overflow; the new arity check rejects it (SQLite rejects it too), so those
  two tests now format invariantly.

**Changed 2026-12-16 (issue #674, step 2; recommendation 3):** `INSERT … VALUES` and `UPDATE … SET … [WHERE …]` whose
values are parameters or literals no longer render them into the statement text — the row (or the SET values) is built
from the parameter objects. Every other shape keeps the binder (see `docs/TOOL_AUTHORS.md` for the list).

**Location:** `src/SharpCoreDB/Services/PreparedStatements.cs` (`ParameterBinder.FormatParameter`, lines 478-510),
`src/SharpCoreDB/Services/SqlParser.Core.cs:193` (`Execute(sql, parameters)` → `BindParameters`), and
`src/SharpCoreDB/Services/SqlParser.DML.cs` (`ParseMultiRowInsertValues` 584-628, `FindMatchingCloseParen`
633-661, `ParseInsertValues` 664-823).

- `ExecuteSQL(sql, parameters)` renders every value back **into the statement text**
  (`FormatParameter` returns `'it''s'` for `it's`, `[0.5, 0.25]` for a `float[]`, `NULL` for null) and then
  hands the *rendered* statement to the ordinary parser. The value therefore becomes parser input, and
  correctness depends on the formatter and the literal scanner agreeing exactly.
- They do not agree. The scanner toggles quote state on every `'` whose previously **appended** character is
  not a backslash (`SqlParser.DML.cs:709-717`): standard SQL quote-doubling is not an escape, and there is no
  `toggles == 3` branch, so after a doubled quote the scanner considers itself **outside** the literal for the
  rest of it.

**Reproduced** with `CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT)` and
`INSERT INTO t VALUES (1, @text, 'tail')`:

| `@text` | What is stored |
|---|---|
| `it's fine, really` | `a = "its fine"`, `b = "really, tail"` — apostrophe dropped, literal split at the comma, **tail shifted into the next column** |
| `a stray \' apostrophe, then a comma` | `InvalidOperationException: Mismatched parentheses in VALUES clause` |
| `ends with a backslash \` | `InvalidOperationException: Mismatched parentheses in VALUES clause` |
| `the mask (see below, the reader) wins, and then it records iterations)` | correct — parens and commas alone are safe, which is why the defect hides |

**Consequence:** a value may land in the **neighbouring column**, including a non-text one. SharpAgent saw it as
`Invalid VECTOR literal '… iterations)'` on `embedding`, and before that as rows rejected with "Mismatched
parentheses". Silent data corruption is the more dangerous half: nothing is thrown for the apostrophe case.

**Why the scanners disagree.** There are four independent quote scanners, each with slightly different rules:

- `SqlParser.ParseInsertValues` / `FindMatchingCloseParen` — backslash-aware, doubling-unaware.
- `SqlInPredicate.SplitTopLevelComma` (`SqlInPredicate.cs:408-456`, the one UPDATE's `SET` list uses) —
  quote/paren/bracket-aware, doubling-unaware, backslash-unaware (`inString = c != quote`).
- `PreparedStatement.ExtractParameterPositions` / `ExtractNamedParameters` (`PreparedStatements.cs:101-194`) —
  backslash-aware, doubling-unaware.
- `ParameterExtractor` — its own copy of the same idea.

And `InsertValuesParsingTests` currently **pins the corruption as intended**:
`DoubledQuote_IsDroppedAndContentConcatenated_NotEscaped` asserts `'it''s'` → `its`, and
`BackslashEscapedQuote_IsKeptVerbatim_AndDoesNotToggle` asserts that a backslash suppresses the toggle.

**Workaround in SharpAgent:** never send free-form text through `ExecuteSQL(sql, parameters)`. Writes go through
`ITable.Insert` / `UpdateByPrimaryKey` with native values (`src/SharpCoreAgent.Indexing/IndexSql.cs`), which
never renders a statement, so no escaping question arises. This is a consumer-side workaround, not a fix: the
same corruption is reachable from any `ExecuteSQL` call with a text parameter.

**Recommendation (in this order):** ✅ 1, 2 and 4 are implemented (see *Fix* above). 3 remains an optional
optimisation. The original analysis is kept below as the record of what was wrong.

1. **Assert the arity.** After `ParseMultiRowInsertValues`, compare `rowValues.Count` with the resolved column
   list and throw naming the column, the literal index and the offset instead of letting a shifted value reach
   `ParseValue`. Converts silent corruption into a loud, diagnosable error, with no hot-path cost.
2. **One scanner, one escaping convention.** Extract a single `SqlLiteralScanner` used by the VALUES splitter,
   `FindMatchingCloseParen`, `SplitTopLevelComma` and both `Extract*` methods, implementing SQL's actual rules
   (`''` inside a literal is one quote and does **not** close it; a backslash is data, not an escape), and make
   `FormatParameter` emit exactly what that scanner reads back — `'` → `''`, and either escape `\` as `\\` or,
   preferably, stop treating `\` as an escape anywhere. Then "any string round-trips byte-exact" becomes a
   testable property rather than a coincidence.
3. **Stop rendering values into statements.** For simple single-table `INSERT … VALUES (…, @p, …)` /
   `UPDATE … SET col = @p WHERE pk = @pk`, build the row dictionary from the parameter objects and call the
   table API the SQL path already ends in (`Table.Insert`, `Table.InsertBatch`, `Table.UpdateByPrimaryKey`).
   No text is produced, so nothing can be mis-escaped, and the statement avoids a format-then-parse round trip.
   The engine already shape-gates a "simple select" plan, so the precedent exists.
4. **Replace the two pinning tests** with round-trip tests (`ExecuteSQL` with a parameter, read back, compare
   byte-exact) over: apostrophes, doubled quotes, backslashes before quotes, trailing backslashes, braces,
   parens, brackets, embedded commas, newlines and non-ASCII. Keep `InsertValuesParsingTests`' literal
   `INSERT … VALUES` cases that assert genuine SQL behaviour, and correct `'it''s'` → `it's`.

**Guardrail for step 2:** the multi-row VALUES scan is a measured hot path (comments at
`SqlParser.DML.cs:572-583` and `:436-450` record the numbers). Any rewrite must keep the slice fast path for
literals without doubling or backslashes, and re-run `--multirowinsert` plus the `WritePathProfiler`
attribution before merge.

---

## 8. ✅ FIXED (directory storage) — An UPDATE that moves a PRIMARY KEY onto an existing key lost a row

> ✅ **FIXED (2026-11-17, `fix/pk-update-and-unique-constraints`) on directory storage.** Every UPDATE path —
> `Table.UpdateAffectedCount` (SQL UPDATE), `UpdateMultipleCore` (`ExecuteBatchSQL` and the structured batch API) and
> `UpdateByPrimaryKey` — now validates a new key before any row is written: a key another row holds, or a SET of the key
> that matches more than one row, is rejected and nothing changes. Pinned by `PrimaryKeyUpdateTests` (columnar and
> page-based, in the session and after a reopen). The single-file half — a duplicated key, not a lost row — is the same
> composite-key question as §11 and is tracked there.

Found 2026-11-17. Neither storage mode checks the new key of an UPDATE that changes the primary key:

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, email TEXT);
INSERT INTO t (id, email) VALUES (1, 'a@x');
INSERT INTO t (id, email) VALUES (3, 'c@x');
UPDATE t SET id = 1 WHERE id = 3;   -- SQLite: UNIQUE constraint failed: t.id
SELECT id FROM t;
```

- **Directory storage:** the UPDATE is accepted and the original row `1` is **lost** (silent data loss).
- **Single-file storage:** the UPDATE is accepted and two rows carry id `1`.

**Why it is open:** the directory-mode fix belongs in `Table.Update`, the write path the performance gate in
`docs/performance/AUTONOMOUS_AGENT_BRIEF.md` guards; it needs its own change with a gate run.

---

## 9. ✅ FIXED (both storage modes) — A column-level `UNIQUE` constraint was not enforced

> ✅ **FIXED (2026-11-17, `fix/pk-update-and-unique-constraints`) on directory storage.** A single-column UNIQUE
> (column-level or table-level `UNIQUE (col)`) gets an automatic unique hash index, as SQLite's `sqlite_autoindex_…` —
> registered at CREATE TABLE and on every open, so existing tables are covered. INSERT, multi-row INSERT (now atomic on
> tables with a unique index) and every UPDATE path are checked; NULLs never conflict. On the way: a UNIQUE *index* was
> enforced only by a single-row INSERT into a columnar table, and a second NULL was rejected as a duplicate. Pinned by
> `UniqueConstraintTests` (columnar and page-based). A multi-column `UNIQUE (a, b)` is enforced too since
> `fix/composite-keys-update-atomicity-orderby` (INSERT, multi-row INSERT and UPDATE; `CompositeKeyTests`).
>
> ✅ **FIXED on single-file storage too (2026-12-10, `fix/catalog-persistence`).** The persisted `ColumnFlags.Unique` is
> ambiguous there (it is written for every inline PRIMARY KEY column, so a reopened file cannot tell a declared UNIQUE
> from an EF Core composite key's column), so the constraint lists travel in the catalog block instead
> (`DatabaseCatalogDto.TableUniques`, where a table's CHECK expressions already live) and are restored on open. Every
> single-file write path enforces them through the table's unique-key sets — the same canonical tuples the primary key
> uses — on INSERT, batch INSERT and UPDATE, with `NULL` parts distinct as in SQLite. Pinned by
> `SingleFileUniqueIndexTests.ColumnUniqueConstraint_OnSingleFile_IsEnforcedAndSurvivesAReopen` (red before).

Found 2026-11-17. A column declared `UNIQUE` accepts duplicates on both storage modes:

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, email TEXT UNIQUE);
INSERT INTO t (id, email) VALUES (1, 'a@x');
INSERT INTO t (id, email) VALUES (2, 'a@x');   -- SQLite: UNIQUE constraint failed: t.email; SharpCoreDB: accepted
```

A UNIQUE *index* is enforced on directory storage; the column constraint is parsed and, on single-file storage,
persisted as `ColumnFlags.Unique`, but no write path checks it. **Why it is open:** same write-path gate as §8.

---

## 10. ✅ FIXED (plan 009, D2=A) — Single-file storage ignores a column's declared `COLLATE`

> ✅ **FIXED (2026-11-30, `specs/009-owner-decisions` D2=A).** The owner approved the format extension:
> the collation is persisted in free bits 8–11 of `ColumnDefinitionEntry.Flags` (a file written before
> decodes to 0 = BINARY, i.e. its old behaviour, so old files keep working). `COLLATE NOCASE | RTRIM |
> BINARY | UNICODE` is parsed by the single-file DDL, reloaded on reopen, honoured by the WHERE evaluator
> (`=`, ranges, BETWEEN — the ordinal fast path is bypassed for such a column), by ORDER BY, and by key
> uniqueness (the tuple key canonicalises through `CanonicalKeyPart`: upper-invariant for NOCASE, trimmed
> for RTRIM, culture-upper for UNICODE). The last part was still wrong after the first delivery: RTRIM
> compared ordinally and a NOCASE key accepted `'aa'` and `'AA'` as distinct rows while `WHERE k = 'AA'`
> matched both — fixed on 2026-11-30. Pinned by `SingleFileCollationTests` (WHERE equality/range/BETWEEN,
> BINARY staying case-sensitive, ORDER BY, RTRIM, reopen) and the `NoCaseKey_*` / `RTrimKey_*` cases in
> `SingleFileKeyMoveTests`. The previously skipped
> `SingleTableOrderByTests.OrderBy_ColumnDeclaredNoCase_OnSingleFile_SortsCaseInsensitively` runs and passes.

Found 2026-11-17. On single-file storage `CREATE TABLE t (name TEXT COLLATE NOCASE)` behaves as BINARY: `WHERE
name = 'X'` does not match `'x'`, and `ORDER BY name` sorts case-sensitively. Directory storage honours it.

Three gaps make it up: the single-file `CREATE TABLE` parser (`DatabaseExtensions`) does not read `COLLATE`; the
single-file column entry (`ColumnDefinitionEntry`, 48 bytes) has no collation field; and the single-file WHERE
evaluator (`SingleFileTable.EvaluateSingleCondition`) is static and has no collation support.

**Decision needed (given):** persisting the collation meant claiming spare bits of `ColumnDefinitionEntry.Flags` (bits 8–11
hold `CollationType`; a file written before reads as 0 = BINARY, today's behaviour). That is compatible with
`docs/manual/upgrade-and-downgrade.md` — old files keep working, downgrade is already unsupported. A
`Locale(…)` collation would still need a name field.

---

## 11. ✅ FIXED (plan 009, D1=A) — PRIMARY KEY uniqueness and composite keys

> ✅ **FIXED (2026-11-30, `specs/009-owner-decisions` D1=A).** Single-file tables created by this version
> persist **every** key column and set a marker bit (6) in the table entry, and the key tuple's uniqueness is
> enforced on INSERT, multi-row INSERT and every UPDATE path; files written before the marker stay unenforced
> (their key columns were never recorded, and enforcing there could reject legitimate rows). A composite key
> is enforced as SQLite enforces it in a rowid table: a UNIQUE constraint over all its columns. The 2026-11-30
> follow-up closed the remaining write paths and made the check atomic: all four UPDATE paths validate the
> prospective tuple **before** the first write (one shared `ApplyMatchedUpdates`), `UpdateByPrimaryKey` had no
> uniqueness check at all, and `DELETE FROM t` without a WHERE clause left every key claimed. Pinned by the
> enabled single-file cases in `PrimaryKeyUniquenessTests`, `CompositeKeyTests` (all modes) and
> `SingleFileKeyMoveTests` (17 cases, 9 red before). Directory storage was fixed on
> `fix/composite-keys-update-atomicity-orderby` earlier (see below).

Found 2026-11-17 while fixing single-file constraint enforcement.

- **Single-file storage does not enforce PRIMARY KEY uniqueness.** `INSERT … VALUES (2, 'y'), (1, 'dup')` into a
  table already holding id 1 leaves two rows with id 1, and an UPDATE that moves a key onto an existing one (§8's
  single-file half) duplicates it.
- **Neither mode models a composite key.** EF Core's `EnsureCreated` (`SharpCoreDBDatabaseCreator`) declares one
  inline `PRIMARY KEY` per key column; both storage modes keep only the *last* such column as `PrimaryKeyIndex`.
  Directory storage then enforces uniqueness on that one column — a false violation as soon as two rows share it
  (order lines numbered 1, 2, … per order) — and single-file storage enforces nothing. SQLite rejects the
  declaration outright ("table has more than one primary key").

**Why single-file enforcement was not simply switched on:** its format persists `ColumnFlags.PrimaryKey` on that one
column only, so a file cannot tell a single-column key from a composite key that lost its other columns. Enforcing
single-column uniqueness would make existing EF Core single-file databases with composite keys reject legitimate
inserts after an upgrade — exactly what `CompleteExampleIntegrationTests.CompositeKey_*` showed when it was tried.

**Decision needed:** model composite keys (persist the `PrimaryKey` flag on every key column and enforce uniqueness
on the tuple — for files written before, there is no way to recover the lost key columns, so they would stay
unenforced), and only then enforce single-column uniqueness on single-file storage. Pinned by the skipped
single-file cases in `PrimaryKeyUniquenessTests`.

---

## 12. ✅ FIXED — Single-file storage refused `CREATE UNIQUE INDEX` and had no user store

> ✅ **FIXED (2026-12-10, `fix/catalog-persistence`).** Two capabilities the directory layout had and the single-file layout
> did not:
>
> - **`CREATE UNIQUE INDEX`** was refused by `.scdb` (2.3.9's honest answer to "I can record it but never check it"). It is
>   now accepted and enforced through the table's unique-key sets — canonical, collation-aware tuples maintained on INSERT,
>   batch INSERT, UPDATE and DELETE and rebuilt on open from the catalog block. `NULL` key parts are distinct, and
>   `CREATE UNIQUE INDEX` over data that already holds a duplicate is refused instead of registered. `DROP INDEX` stops the
>   enforcement. Fixed with it: `CREATE INDEX … ON t(a, b)` persisted **only the first column** on `.scdb`.
> - **`CreateUser`/`Login`** threw `NotSupportedException` on `.scdb`, so a single-file deployment had no database users.
>   The store is now the same document `users.json` holds, kept in a `sys:users` block (covered by the file's encryption,
>   written and flushed like a schema write), and a migration carries it in both directions.
>
> Pinned by `SingleFileUniqueIndexTests` (9), `SingleFileUserStoreTests` (5), `IndexPersistenceTests` and the migration
> suite — **13 of the 13 new cases failed with the `src` change stashed**.

**Resolved design notes (current behavior):**

- A logical copy carries each table's **key sequence** (2026-12-10), so a retired key stays retired; WAL frames are not
  carried and need not be — the target writes its own log, and only committed rows are replayed.
- **A built vector index is persisted as data, not only as its definition** (2026-12-10). The graph `CREATE VECTOR INDEX`
  builds is serialized into an artifact (`vec_<table>_<column>.bin` beside a directory database, a `sys:vec:<table>.<column>`
  block in a `.scdb` file) together with a SHA-256 fingerprint of the vector column, and restored on the next open — so a
  restart answers from the stored graph instead of rebuilding it. A fingerprint that no longer matches (an insert, a delete,
  an edited embedding) discards the artifact and the query scans, and a close after such a write deletes it rather than
  re-stamping the stale graph. Single-file storage had **no vector optimizer attached at all** before this, so a `.scdb`
  deployment could not accelerate a vector query even in the session that declared the index. Pinned by
  `VectorArtifactPersistenceTests` and `VectorIndexPersistenceTests`.
- `StorageFormatSwitcher.SwitchToScdbAsync`/`SwitchToDirectoryAsync` **do** convert when given both master passwords; the
  password-less overloads still refuse, because the switcher wraps an already-open provider and holds no password with which
  to open a second database. `ScdbMigrator` (also with both passwords) is the direct route.
- The single-writer rule applies to the user store like every other write path: a second read-write handle in the same
  process is rejected with `DatabaseInUseException` for a directory database (unless `ConcurrencyMode.MultiWriter` is
  enabled) and for a single-file database (pinned by `DirectorySingleWriterIssue1201Tests` and
  `StorageCorruptionIssue1168Tests`). Read-only handles can live beside a writer and see committed changes. In
  `MultiWriter` mode, directory handles remain coherent through the per-document gate and re-read, so a
  `DeleteUser`/`ChangeUserPassword` through one handle is not undone by a write from another (pinned by
  `UserManagementTests`). Manage single-file users through one write handle; other handles see the changes when they
  open the file.

---

## 13. ✅ FIXED — An unknown column was projected as a blank one (views and tables)

> ✅ **FIXED (2026-12-10, `fix/catalog-persistence`).** `SELECT body FROM <view>` where the view projects only `id` — and
> `SELECT missing FROM t` on a plain table — came back as a row whose column was `NULL` in every row, so the query
> "succeeded" against a column that does not exist. Both projection paths now answer SQLite's `no such column: <name>`: the
> row projection (`ProjectColumns`) and the derived-table/`AstExecutor` path that expands a view. Computed items
> (`upper(name) AS n`) and columns that merely hold `NULL` are unaffected. Pinned by `ViewMissingColumnTests` — **all 4
> cases failed before** (both layouts, view and table).
>
> The rule's exact scope, so it is not read as more than it is: it refuses a name the row does not carry — bare **or
> qualified** — which is what "the view does not project it" looks like. 2.3.9 first scoped it to unqualified names only,
> because a qualified reference could be unresolvable for a reason that was the engine's fault; that fault is fixed (part 13
> and `internals/DERIVED_TABLE_PROJECTION_PLAN.md`): an outer join's empty side now contributes its declared columns as
> `NULL`, and a JOIN after a derived `FROM (SELECT …)` is executed instead of dropped. A SELECT-list literal (`SELECT 1`,
> `'x'`, `NULL`) is a value and is projected as one by both paths. Both shapes are pinned by `ViewMissingColumnTests` and
> `JoinProjectionColumnTests` (both layouts).
>
> Hardening done in the same pass, each with its own pin:
>
> - **The data-file path is stored relative** (`notes.dat`) instead of absolute, so directory metadata describes the
>   database rather than the folder it was created in; older files keep working and become relative on the next save.
>   `DirectoryDatabaseRelocationTests.DirectoryDatabase_PersistsItsDataFilesByFileName`.
> - **`QueryPlan.ToJson()` is AOT-safe** — it used the reflection `JsonSerializer.Serialize(object)` overload
>   (IL2026/IL3050 for every native-AOT consumer of the plan contract) and now serializes through the source-generated
>   metadata. Measured: a `PublishAot` of the probe went from **4 warnings to 0**. `QueryPlanJsonTests`.
> - **The user store is manageable** — `UserExists`, `GetUsers`, `DeleteUser`, `ChangeUserPassword` (default interface
>   members, so an older implementation still compiles), with the password change rotating the user's salt.
>   `UserManagementTests`.
> - **`StorageFormatSwitcher` converts when given both master passwords** and points `CurrentProvider` at the new layout;
>   the password-less overloads still refuse. `StorageFormatSwitcherTests`.
> - **The native-AOT probe lives in the repository** (`tests/SharpCoreDB.AotProbe`) with the commands in its `README.md`,
>   so the "no reflection" claim is reproducible without this session.

---

## Priority summary

| # | Issue | Severity | Status in ServiceMq.SharpCoreDb | In SharpCoreDB 2.1.0 |
|---|-------|----------|----------------------------------|----------------------|
| 1 | Table data not encrypted | 🔴 High | Provider-level AES-256-GCM | **Fixed** — per-record AES-256-GCM on by default (`EnableAtRestRecordEncryption`), flippable since 2026-09-13 |
| 2 | `Table.Insert` AOORE after reopen | 🟠 Medium | `RepairTableSchemaLists()` | **Fixed** — `Load()` pads every per-column list |
| 3 | Single-file no-op index | 🟠 Medium | Directory mode forced | **Fixed** — `SingleFileTable` keeps a PK hash index |
| 4 | No read-after-write flush | 🟡 Low | Flush calls in provider | **Fixed in two layers** — `ExecuteQuery` flushes pending batch writes; the storage provider drains its write-behind queue before a block read (§4) |
| 5 | SQL validator `@` prefix | 🟡 Low | Keys without `@` prefix | **Fixed** — `NormalizeKey` strips `@` / `:` |
| 6 | INTEGER → Int32 | 🟡 Low | `BIGINT` columns | **Still the default** — opt in with `UseSqliteIntegerAffinity` |
| 7 | Bound text re-parsed as SQL | 🔴 High | Write through `ITable.Insert` instead of SQL text | **Fixed** — one `SqlLiteralScanner` (SQL/SQLite: a doubled quote is one quote, a backslash is data) behind every scanner; `ParseValue` strips one pair and un-collapses doubling; a tuple with too many values is rejected. `ParameterLiteralRoundTripTests` 74/74 |
| 8 | PK-changing UPDATE loses/duplicates a row | 🔴 High | — | **Fixed on both storage modes** — every UPDATE path validates the prospective key before writing; single-file moved to one shared atomic applier on 2026-11-30 (`ApplyMatchedUpdates`) |
| 9 | Column `UNIQUE` not enforced | 🟠 Medium | — | **Fixed on both storage modes** — directory storage through an automatic unique index (composite `UNIQUE (a, b)` included); single-file through the catalog block's constraint lists and the table's unique-key sets (2026-12-10) |
| 10 | Single-file ignores `COLLATE` | 🟡 Low | — | **Fixed (D2=A)** — parsed, persisted (flags bits 8–11), reloaded, honoured in WHERE/ORDER BY/keys; RTRIM and collation-aware key uniqueness added 2026-11-30 (§10) |
| 11 | PK uniqueness / composite keys | 🔴 High | — | **Fixed (D1=A)** on both modes for tables created by this version — every key column persisted + marker bit, tuple uniqueness on INSERT/multi-row/UPDATE; older files stay unenforced by design (§11) |
| 12 | Single-file: no `UNIQUE INDEX` enforcement, no user store | 🟠 Medium | — | **Fixed** — `CREATE UNIQUE INDEX` and column `UNIQUE` are enforced through the table's unique-key sets; users live in a `sys:users` block and travel with a migration (§12) |
| 13 | Unknown column returned a blank value | 🟠 Medium | — | **Fixed** — both projection paths answer `no such column: <name>`; with it: relative data-file paths, AOT-safe `QueryPlan.ToJson`, the user-store management API and the `StorageFormatSwitcher` password overloads (§13) |