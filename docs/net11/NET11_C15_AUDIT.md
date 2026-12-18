# .NET 11 / C# 15 audit — performance and API-stability opportunities

> Date: 2026-12-16 · Branch: `master` @ `f35576c6` (2.3.12 line) · SDK: 11.0.101 (pin 11.0.100, `rollForward: latestPatch`)
> Status: **audit only, nothing changed in code.** Every claim below names the file and line it was read from,
> or the command that produced the number.

## 1. Scope and method

- **Pattern sweep over the whole source tree** (880 `.cs` files, ~210 000 lines under `src/`) with `git grep` for
  .NET 11 / C# 15 feature usage: `SearchValues`, `Frozen*`, `System.Threading.Lock`, `params`, `Zstandard*`,
  `NET11_0_OR_GREATER`, `extension(`, `[with(`, `union`, `closed`, `field`, `required`, `ArrayPool`, `stackalloc`,
  `Vector256/512/128`, `Avx512`, `Vnni`, `Sve2`, `JsonSerializer`, `GeneratedRegex`, `Dictionary<string, object`,
  `ReadOnlySpan`, `SHA256.HashData`, `Convert.ToHexString`, `Parallel.For`, `new MemoryStream`, `IndexOfAny`.
- **Targeted review** of the hot paths that matter for this request: the parser/classifier (`SqlParser.DML.cs`,
  `SqlFunctionNames.cs`, `SqlScalarExpression.cs`, `SimpleSelectPlan.cs`), compression (`BlockCompressor.cs`),
  SIMD (`SimdHelper.*`, `DistanceMetrics.cs`), JSON/AOT (`AotJsonSerializer.cs`, the two source-gen contexts,
  `VectorBinaryCodec.cs`, `SingleFileCatalog.cs`, `BTreeIndexManager.cs`), locks (`Table.cs`, `Table.StorageEngine.cs`)
  and the legacy `ScdbFile`.
- **Runtime checks on this machine**:
  - `dotnet build src/SharpCoreDB/SharpCoreDB.csproj -c Release -f net11.0 -p:IsAotCompatible=true --no-restore`
    → **0 errors, 274 warnings, 0 `IL2026`/`IL3050`/other IL warnings**; `EnableAotAnalyzer=true`,
    `EnableTrimAnalyzer=true`, `Features=;runtime-async=on`, `LangVersion=15.0` confirmed with
    `dotnet msbuild -getProperty:...`.
  - `tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~Net11'`
    → **9 tests, 0 failed** (RuntimeAsyncCodegen, UnionOutcome, Net11Additions, InsertBatchAllocation).
- **Official feature lists** used as the checklist: *What's new in C# 15* and *What's new in .NET 11*
  (runtime + libraries, GA docs updated 2026-11-10/12), plus the repository's own
  `docs/performance/NET11_C15_PERFORMANCE_PLAN.md`, `ROADMAP.md` and `.github/CODING_STANDARDS.md`.

## 2. Verdict at a glance

| Area | State today | Action suggested |
|---|---|---|
| TFM / language | **Done.** All 29 `src` projects `net11.0`, `LangVersion 15.0` repo-wide | none |
| Runtime Async | **Done.** One definition in `Directory.Build.targets:13-15`, canary test green | none |
| C# 15 surface | **Done (opt-in).** `SharpCoreDB.Unions` (`union`), `SharpCoreDB.Net11` (`extension` indexer, `[with(capacity:)]`, `closed`) | keep additive; no retrofits |
| .NET 11 Zstd | **Done.** Span `ZstandardEncoder` + `Reset()` + pool (`BlockCompressor.cs:150-203`) | reuse the same shape for GZip/Brotli (§4.2) |
| Native AOT / trim | **Already clean.** 0 IL warnings with `IsAotCompatible=true`; contexts + `AotJsonSerializer` cover the old gaps | put `IsAotCompatible` in the csproj + update the stale roadmap item (§4.6, §6) |
| SIMD | **Intrinsics only, standards respected** (no `System.Numerics.Vector<T>`) — but `ComputeHashCode` is not actually vectorised | fix `ComputeHashCode` (§4.1); lane APIs / VNNI have no target yet (§4.10) |
| Parser allocations (plan P2) | **Open.** `ToUpperInvariant` copies, one dead method that does one | delete dead method now; `TryParsePartial`/span compares as part of P2 (§4.3, §4.7) |
| API stability tooling | **Core package done (session 116; baseline advanced to 2.3.12 in the 2.3.13 release bump).** `EnablePackageValidation` + baseline 2.3.12 on `SharpCoreDB`; other shipping packages pending rollout | roll out to the other shipping packages if stable (§5.1) |
| Legacy `ScdbFile` | **Public but non-functional** (roadmap §"In Progress") | `[Obsolete]` now; owner decides finish/remove (§5.2) |
| Roadmap accuracy | **Stale in 3 places** (AOT warnings, Aspire blocker, `LangVersion preview`) | doc sync is the cheapest quick hit (§6) |

## 3. Already in place — do not redo

These are the items a "C# 15 / .NET 11 improvement pass" usually proposes; in this repository they are already
done and measured, so they must not be re-proposed or re-done:

1. **`net11.0` only, C# 15 only** — every `src/**/*.csproj` has `<TargetFramework>net11.0</TargetFramework>`;
   `Directory.Build.props:36` and every csproj set `<LangVersion>15.0</LangVersion>`. `global.json` pins 11.0.100.
2. **Runtime Async on every net11.0 project** — `Directory.Build.targets:13-15`
   (`Features=runtime-async=on`, per-project opt-out `UseRuntimeAsync=false`); effect and limits documented in
   `docs/net11/UPGRADE.md:39-61`; canary `tests/SharpCoreDB.Tests/Net11/RuntimeAsyncCodegenTests.cs` (green: 9/9
   Net11 tests pass).
3. **C# 15 language features are exposed as an additive, opt-in surface**:
   - `union` keyword, exhaustive switch: `src/SharpCoreDB/Net11/Unions/UnionOutcomes.cs:64-76`.
   - extension indexer `db["name"]`, collection-expression argument `[with(capacity: …)]`, `closed class`:
     `src/SharpCoreDB/Net11/Net11Additions.cs:26-64`.
   - Nothing shipped was retrofitted (`QueryResult`, `ExecuteResult`, `BuildResult` unchanged) — that is the right
     call for a stable API and should stay that way.
4. **.NET 11 native Zstandard, span path** — `BlockCompressor.cs:31-54,124-224`: `ZstandardEncoder` + `Reset()` +
   `ArrayPool<byte>` destination, thread-static reuse, checksum on; fallback to the stream path on any premise
   failure; round-trip pinned in `tests/SharpCoreDB.Tests/Storage/CompressionLevelTests.cs`.
5. **AOT-safe JSON** — `AotJsonSerializer.cs:43-57` chooses the framework reflection resolver on JIT
   (`IsReflectionEnabledByDefault`) and `JsonTypeInfoResolver.Combine(SharpCoreDBJsonContext.Default,
   SharpCoreDBAotJsonContext.Default)` under AOT/trim. `VectorBinaryCodec.TryParse` uses
   `AotJsonSerializer.Deserialize<float[]>` (`VectorBinaryCodec.cs:256`) and `float[]` is declared on
   `SharpCoreDBAotJsonContext.cs:24`; `SingleFileCatalog.cs:70-72` uses `DatabaseCatalogDto` from
   `JsonSerializerContext.cs:44`. The former AOT gaps called out in the roadmap (B-tree reflection,
   `.scdb` JSON, `ParseVectorValue`) are **already closed in code** — see §6.
6. **SIMD standards respected** — grep for `System.Numerics.Vector<` in `src/` returns only three *comments*
   stating it is banned (`Table.StructScanning.cs:13`, `PlatformOptimizations.cs:2`, `SimdFilter.cs:9`).
   Everything else is `System.Runtime.Intrinsics` with AVX-512 → AVX2 → SSE / AdvSimd tiers, FMA where useful
   (e.g. `DistanceMetrics.cs:22-140`).
7. **Dependencies on .NET 11 majors** — EF Core / Extensions / ASP.NET Core `11.0.1`, Aspire.Hosting `17.0.1`,
   Microsoft.Data.Sqlite `11.0.1`, xunit.v3 `4.0.4`, Grpc `2.85.0` (`Directory.Packages.props`), with the
   CVE pins commented in place (`Microsoft.Bcl.Cryptography`, `Microsoft.Identity.Web`, ImageSharp/MySqlConnector).
8. **Compiler features already in use**: 15 `[GeneratedRegex]` declarations, `required` (982 sites), `ArrayPool`
   (157), `stackalloc` (92), `ReadOnlySpan<T>` (593), `SHA256.HashData` (18), `Convert.ToHexString` (16) — the
   "modern C# patterns" baseline is present. C# 14's `field` keyword is only used twice, which is fine (the
   standards prefer auto-properties where no logic is needed).

## 4. Findings — C# 15 / .NET 11 opportunities, ranked

### 4.1 `SimdHelper.ComputeHashCode*` is not vectorised (hot path, output-compatible fix)

**Where:** `src/SharpCoreDB/Services/SimdHelper.Operations.cs:62-106` (AVX2), `:108-150` (SSE2), `:152-195` (NEON).
**Callers (hot):** `Core/File/PageSerializer.cs:198` (per-page checksum), `DataStructures/HashIndex.cs:1024`
(byte-key hash), `Services/Storage.Advanced.cs:76` (page checksum verification).

The AVX2 path loads 32 bytes into a `Vector256<byte>` and then walks it **element by element** with
`dataVec.GetElement(j)` inside an FNV-1a scalar chain:

```csharp
Vector256<byte> dataVec = Avx.LoadVector256(ptr + i);
for (int j = 0; j < 32; j++) { hashAccumulator ^= dataVec.GetElement(j); hashAccumulator *= FnvPrime; }
```

FNV-1a is inherently serial per byte, so the vector load buys nothing and `GetElement` on a runtime-variable
index is not a cheap instruction — this is very likely *slower* than a plain pointer loop, and it runs once per
storage page and per byte-key hash. The fix that cannot change any stored value: drop the vector load and read
`ptr[i]` directly (`Unsafe.Add`/`MemoryMarshal.GetReference` loop); the hash output stays bit-identical, so
persisted page checksums stay valid. **Rails:** a test that pins the checksum for a few known buffers
before/after, the storage suite, and the write-path gate (page checksum is on the write path). A different hash
(a multi-lane FNV or `System.IO.Hashing.XxHash32` — mentioned at `Storage/HybridWalEntry.cs:127`) would change
stored checksums and therefore needs a format decision, not this fix.

### 4.2 Brotli/GZip still take the stream + `MemoryStream` path — .NET 11 has span encoders for both

**Where:** `BlockCompressor.cs:56-61` (`Compress`: `new MemoryStream(...)`, `CreateCompressor`, `output.ToArray()`)
and `:76-85` (`Decompress`: `new MemoryStream(data.ToArray())`, `CopyTo`, `ToArray()`). Only Zstd got the span
path (§3.4); the comment at `:32-49` records the measured win there (2 480 B → ~77 B per 4 KB block,
33 896 B → ~785 B per 64 KB block).

.NET 11 adds span-based `DeflateEncoder`/`DeflateDecoder`, `ZLibEncoder`/`ZLibDecoder`, `GZipEncoder`/
`GZipDecoder` (with `Reset()`, the same shape as `ZstandardEncoder`); `BrotliEncoder`/`BrotliDecoder` have
existed since .NET 8. So GZip and Brotli can follow the exact Zstd pattern already in this file: thread-static
encoder + `Reset()` + `ArrayPool` destination for `Compress`, and a decoder the caller sizes from the known
block bound for `Decompress` (the Zstd comment at `:69-75` explains why decompress stayed stream-based — the
destination size must be known; for blocks the caller does know the bound, so this can be revisited only with a
reader-shaped measurement, as the comment requires).

**Compatibility note that must be tested:** .NET 11 changes `DeflateStream`/`GZipStream` to always write
header+footer, even for an empty payload (previously a 0-byte write produced a 0-byte stream). `Compress` with
`data.IsEmpty` and `GZip` therefore produces a different byte sequence on .NET 11 than on .NET 10. There is no
empty-payload case in `CompressionLevelTests.cs` today (grep for `empty` only hits `span.IsEmpty`); add one
before touching this path. **Rails:** round-trip tests for both modes around the threshold sizes, the
empty-payload test, storage suite, write-path gate.

**Resolved 2026-12-16 (PR #727):** the span path is in `BlockCompressor.Compress` for GZip (`GZipEncoder` +
`Reset()`, thread-static, quality 1/6/9) and Brotli (`BrotliEncoder.TryCompress`, quality 1/4/11, window 22)
into the pooled destination; decompression stays stream-based as the Zstd precedent requires. The empty-payload
test (`BlockCompressor_EmptyPayload_ProducesValidFrameThatRoundTrips`), the per-block-size round-trip theories,
the cross-reader tests (`GZipStream`/`BrotliStream` both directions) and two allocation canaries (≤ 4 096 B per
call) pin it; probe: GZip 9 632 → 3 144 B/op (4 KB) and 148 040 → 49 392 B/op (64 KB), Brotli 9 488 → 3 112 B/op
and 147 732 → 49 192 B/op with 332 → 171 µs (4 KB). See §8.

### 4.3 Parser: a dead method that allocates a full uppercase copy, and the live copies P2 must remove

- **Dead code + allocation:** `RequiresEnhancedParser` (`Services/SqlParser.DML.cs:113-136`) has **no callers**
  (`git grep RequiresEnhancedParser` → the definition plus one comment at `:1147`) and its body starts with
  `var upper = sql.ToUpperInvariant();`. Deleting it is zero-risk and removes a trap.
- **Live per-statement copies:** `ExecuteInternal` at `SqlParser.DML.cs:159-160` does
  `parts[0].ToUpperInvariant().TrimEnd(';')` and `parts[1].ToUpperInvariant()` for every statement. The
  performance plan already names these (`docs/performance/NET11_C15_PERFORMANCE_PLAN.md` §2/§4 P2) and records
  that allocation is ~12 % of UPDATE cost, so this is a **P2 structural item, not a micro-fix**: the plan requires
  a deferred-span representation or a specialised single-assignment struct, default-off behind a flag, and a
  measured timing win before shipping.
- **What .NET 11 / C# adds to P2:**
  - `INumberBase<T>.TryParsePartial` (new in .NET 11) reports consumed input — parse numeric literals/CSV fields
    straight from the statement span instead of slicing a substring first (`SqlParser.Helpers.cs:327-345`
    `ParseValue` and `OptimizedRowParser.ParseCsvRowOptimized` are the call sites to look at).
  - `span.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)` / span `Equals` avoids the uppercase copy
    without changing semantics for ASCII keywords.
  - `SearchValues<char>` for repeated character-set scans: `SqlFunctionNames.Scan` (`SqlFunctionNames.cs:113-182`)
    uses `char.IsLetter`/`IsLetterOrDigit`/`IsWhiteSpace` per char; `SimpleSelectPlan.cs:139,215`
    (`IndexOfAny(['(', ')', ','])`), `Database.Batch.cs:1290` (``IndexOfAny(".\"[]`".AsSpan())``) and
    `SqlParser.DML.cs:2494` (`IndexOfAny(['[', '`'])`) rebuild the needle set per call. A `static readonly
    SearchValues<char>` is the .NET 8+ pattern for a reused set (small; prove with a canary).
- **`SqlFunctionNames.IsKnown`** (`SqlFunctionNames.cs:70-78`) allocates `name.ToUpperInvariant()` per word and is
  called for every identifier in a scanned expression; `AnsweredElsewhere`/`Keywords` are two more static
  `HashSet<string>` read on that path (see §4.5).
- **Live regex on the UPDATE path:** `ExecuteUpdate` starts with `UpdateRegex.Match(...)`
  (`SqlParser.DML.cs:27,3113`, `RegexOptions.Compiled`, so no per-call parse, but the match + `Groups[..].Value`
  allocations are part of the parse cost the plan's P2 targets). Not a C# 15 item; listed so P2 does not forget it.

### 4.4 `System.Threading.Lock` — the project's own standard is not followed on the engine's lock

`.github/CODING_STANDARDS.md` §5 requires `private readonly Lock _x = new();` instead of
`private readonly object _x = new object();`. The engine still has
`private readonly object _engineLock = new object();` (`DataStructures/Table.cs:262`, used at
`Table.StorageEngine.cs:33`), and the whole `src` tree contains only **one** `new Lock(`
(`Services/UserService.cs:62`). With a `Lock` instance the compiler emits the dedicated `Lock.EnterScope()`
lowering (cheaper than `Monitor.Enter`). The swap is source-compatible and behaviour-neutral. There are ~700
`lock (` statements in `src`; most lock an `object` field or a `ReaderWriterLockSlim` (a different type — leave
those). Convert the few hot object gates (`_engineLock` first), not all 700 in one go.

### 4.5 `FrozenSet`/`FrozenDictionary` for static keyword and function sets (candidate, measure first)

`SearchValues`, `FrozenDictionary` and `FrozenSet` appear **0 times** in `src/` (grep). The statically
initialised, never-mutated lookup sets read on the parse/execute path are:

| Set | File:line | Comparer |
|---|---|---|
| `SqlScalarExpression.ScalarFunctions` | `Services/SqlScalarExpression.cs:43` (used by `IsScalarFunction`, `:113`) | Ordinal |
| `SqlFunctionNames.AnsweredElsewhere`, `.Keywords` | `Services/SqlFunctionNames.cs:30,53` | Ordinal |
| `SqlParser.JoinClauseKeywords` | `Services/SqlParser.DML.cs:2475` | OrdinalIgnoreCase |
| `TableDdlGenerator.LeadingKeywords` | `DataStructures/TableDdlGenerator.cs:44` | OrdinalIgnoreCase |
| `SqlDefaultClause.StopWords`, `.EvaluatedExpressions` | `Services/SqlDefaultClause.cs:30,37` | OrdinalIgnoreCase |
| `VectorFunctionProvider.FunctionLookup`, `VectorQueryOptimizer.DistanceFunctions` | `VectorSearch/VectorFunctionProvider.cs:27`, `VectorQueryOptimizer.cs:19` | OrdinalIgnoreCase |

`System.Collections.Frozen.FrozenSet<string>` built with the same comparer has faster `Contains` and no mutable
state; the sets are small (15–60 entries), so treat it as a measured candidate in the P1 allocation/cpu work,
not as a guaranteed win. Note `FrozenSet` keeps the comparer semantics — with `OrdinalIgnoreCase` a lookup must
pass a string that does not need pre-normalisation, so `SqlFunctionNames.IsKnown` (`:72`) still has to be
restructured before the set change pays off.

### 4.6 Build hygiene: the root `Directory.Build.props` is shadowed for the engine project; two MSBuild properties are no-ops

- `src/SharpCoreDB/Directory.Build.props` exists and does **not** import the repository-root
  `Directory.Build.props`. MSBuild uses only the nearest `Directory.Build.props`, so for the main engine project
  the root file's `NoWarn` list (`Directory.Build.props:14-31`) and its `Microsoft.Data.Sqlite` package pin do
  not apply. Verified: `dotnet msbuild src/SharpCoreDB/SharpCoreDB.csproj -getProperty:NoWarn` returns
  `1701;1702;1591;SA1101;SA1633;SA1309;S3267;S1135;S1144;S1172;S2325;S1186;S927;S1006;S4144` — only the csproj
  list — which is why the Release build emits 274 warnings (180 `CS1570`, 66 `CS8625`, 64 `CS8602`, 46 `CS8604`,
  …) that the root list was meant to silence. Fix: add the standard parent import to the nested file, or merge
  the two. (`Directory.Build.targets` at the root *is* picked up, because no nearer targets file exists — that
  is why Runtime Async works.)
- `SharpCoreDB.csproj:38-39` sets `<TieredPGOOptimize>true</TieredPGOOptimize>` and
  `<PublishTieredAot>true</PublishTieredAot>`. Neither property exists in the .NET 11 SDK props/targets (grep of
  `C:\Program Files\dotnet\sdk\11.0.101` — `TieredPGO` exists, the other two do not), so both are silent no-ops;
  remove them or replace with real settings if something was intended.
- `Storage.Append.cs:1363`: `Span<byte> lengthPrefix = stackalloc byte[4];` inside the `foreach` over
  `bufferedOverwrites` triggers `CA2014` (stackalloc in a loop). It is one tiny allocation per table path, not a
  real overflow risk, but hoisting it one line above the loop clears the only CA warning in the engine build.

### 4.7 .NET 11 library APIs that fit existing code (medium term)

| .NET 11 API | Where it fits in this repo | Note |
|---|---|---|
| `INumberBase<T>.TryParsePartial` | `SqlParser.Helpers.cs` `ParseValue`, `OptimizedRowParser.ParseCsvRowOptimized` | part of P2 (§4.3) |
| `System.Buffers.Text.Base64.EncodeToUtf8` / `DecodeFromUtf8` | `ParseBlobValue` (`SqlParser.Helpers.cs:361-374`), `ParameterBinder.FormatParameter` blob rendering | avoids `string`/`byte[]` round-trips |
| `ReadOnlyMemoryStream`, `WritableMemoryStream`, `ReadOnlySequenceStream` | `BinaryProtocolHandler.cs` (10 `new MemoryStream`), `BlockCompressor.Decompress`, `HnswPersistence`, `DeltaOfDeltaCodec`, `GorillaCodec` | removes a defensive copy where the source is already a `Memory<byte>`/`ReadOnlySequence<byte>` |
| `System.Text.Json` union serialization + `JsonPolymorphic(InferClosedTypePolymorphism = true)` | the `SharpCoreDB.Unions` surface and `QueryPlan` hierarchies | only if unions/closed hierarchies ever need JSON; additive tests |
| `Utf16.IsValid` / `Utf16.IndexOfInvalidSubsequence` | text functions / CSV / FTS validation | use only where validation exists or is wanted |
| `CryptographicOperations.FixedTimeEquals(ReadOnlySpan<byte>, byte)` | any 1-byte secret compare | none found today; use when such compares are added |
| `EqualityComparer<T>.Create` | tests / tooling | convenience, not perf |

**Deliberately not recommended now:** `Aes.EncryptKeyWrap`/`DecryptKeyWrap` (would change the on-disk
envelope/key-wrap format — only with a format version + migration); experimental `CompositeMLKem`/`Hpke`
(`SYSLIB5006/5009`, experimental — conflicts with the project's "no prerelease/experimental dependencies"
policy); `Process.Run*` (tooling only); `Random.NextInteger*` (not used).

### 4.8 SIMD: the open roadmap item has no target in the code yet

- **New cross-lane lane APIs** (`Zip`, `Unzip`, `Concat*`, `Reverse`, `CreateGeometricSequence` across
  `Vector64/128/256/512/T`): grep for `Shuffle(`, `UnpackLow/High`, `Hadd`, `HorizontalAdd`,
  `ExtractVector128`, `MoveHighToLow`, `Permute` in `src/` finds only `SimdHelper.HorizontalSumVector256`
  (`SimdHelper.Operations.cs:1054-1062`) using `ExtractVector128` for a sum reduction, which `Vector256.Sum`
  already handles. No shuffle-heavy kernel exists that the new APIs would replace — `docs/net11/UPGRADE.md`
  already says "not applied yet — needs benchmarking"; the audit confirms there is nothing to benchmark yet.
- **AVX-VNNI-512 / SVE2**: VNNI is an integer dot-product instruction; it pays off for int8/uint8 quantisation.
  The vector search today has float32 distance metrics (`DistanceMetrics.cs`) and a 1-bit `BinaryQuantizer`
  (`VectorSearch/Quantization/BinaryQuantizer.cs`, Hamming distance) — no int8 quantiser, so nothing to plug
  VNNI into. Keep the item open until an int8 quantiser is on the roadmap.
- **JIT-level .NET 11 wins** (bounds-check elimination, switch-expression folding, constant-folded
  `SequenceEqual`, devirtualization) are free with the runtime; the only repo-side follow-up is measuring whether
  the hand-written `SimdHelper.SequenceEqual` still beats `Span.SequenceEqual` on .NET 11 (the JIT now folds
  constant-length comparisons) — a candidate, not a change.

### 4.9 C# 15 language features — where they fit, where they would break stability

| Feature (C# 15 GA) | Use today | Recommendation |
|---|---|---|
| Collection expression arguments `[with(...)]` | `Net11Additions.cs:51` demo | syntax sugar equivalent to `new List<T>(capacity)`; existing hot paths already seed capacity; no further gain |
| Union types (`union`) | `Net11/Unions/UnionOutcomes.cs` | keep additive; a `QueryOutcome`-style union can be offered for new APIs (e.g. future backup/restore results) but never replace `QueryResult`/`ExecuteResult`/`BuildResult` |
| Closed hierarchies (`closed`) | `Net11Additions.cs:58-64` (internal demo) | good for **internal** hierarchies; do **not** put `closed` on the public `SqlNode`/`ExpressionNode` (`SqlAst.Core.cs:117,138`) — that removes a public inheritance contract and is a major-version change at most |
| Extension members / extension indexers | `Net11Additions.cs:26-44` (`db["name"]`) | additive ergonomics only; keep in `SharpCoreDB.Net11` (namespace opt-in = no silent behaviour change) |
| Labeled `break`/`continue` | not used | ergonomics for nested loops; no performance effect; adopt where it removes flags (optional) |
| Non-virtual static interface members on older runtimes | n/a | net11-only line — not applicable |
| Memory safety preview (`unsafe` expressions, pointer relaxations) | not used | **do not enable**: needs `<LangVersion>preview</LangVersion>`, which contradicts the pinned `15.0` line, and this is safety-critical storage code |

## 5. API stability

### 5.1 There is no public-API gate in the build (highest-leverage stability item)

`git grep -E 'ApiCompat|PublicApiAnalyzers|EnablePackageValidation'` over all `*.props`, `*.targets`, `*.csproj`
and `Directory.Packages.props` returns **nothing**. That means: nothing in a PR fails when a public signature
changes, a type disappears, or a new public type is added unnoticed. For a package family (28 SharpCoreDB.*
packages on NuGet) whose release notes keep saying "no public signature changed", this is the missing guard rail.
Two additive options, both Microsoft-backed and non-runtime:

1. **`Microsoft.CodeAnalysis.PublicApiAnalyzers`** with committed `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`
   per shipping project — a signature change becomes a visible diff + RS0016/RS0017 diagnostic. No baseline
   needed beyond the first generated file; a `PublicAPI.Unshipped.txt` entry in a PR is a reviewer stop-sign.
2. **Package validation** (`<EnablePackageValidation>true</EnablePackageValidation>` +
   `<PackageValidationBaselineVersion>` in the packable projects) — `dotnet pack` runs ApiCompat against the
   previous NuGet package and fails on a breaking change.

Start with the core `SharpCoreDB` package only; then roll out to the other shipping packages if it works.

**Status (2026-12-17, session 116; baseline advanced in the 2.3.13 release bump):** option 2 implemented on the core
package — `<EnablePackageValidation>true</EnablePackageValidation>` and
`<PackageValidationBaselineVersion>2.3.12</PackageValidationBaselineVersion>` in
`src/SharpCoreDB/SharpCoreDB.csproj` (the baseline was 2.3.11 during session 116 and moved to the now-published
2.3.12 in the 2.3.13 release bump, so the 2.3.13 pack validates against 2.3.12). A clean `dotnet pack -c Release src/SharpCoreDB/SharpCoreDB.csproj`
runs ApiCompat against the cached/published 2.3.11 baseline and succeeds on the current API (only additive
changes since 2.3.11). The pack job in `ci.yml` (`push` to `master`) runs this gate. A local pack over stale
`bin/Release/net11.0/<rid>/SharpCoreDB.dll` outputs fails loudly (CP0001/CP0002/CP0003), which is the intended
guard: the project's conditional RID `None Include`s must point at current outputs or be absent (clean CI
checkouts have none). Rollout to the remaining shipping packages is still open.

### 5.2 Legacy `ScdbFile` is public API that does nothing (roadmap "In Progress")

`src/SharpCoreDB/Storage/Scdb/ScdbFile.cs` is a `public sealed class` in the shipped package with no internal
callers and no tests (`git grep ScdbFile -- src tests` → only its own file):

| Member | Line | What it actually does |
|---|---|---|
| `ReadBlock` | `:118-126` | always `return ReadOnlySpan<byte>.Empty;` ("TODO: block registry lookup") |
| `WriteBlock` | `:134-153` | allocates pages by appending and writes bytes; **does not** register the block, **does not** write a WAL entry; computes `SHA256.HashData(data)` and discards it |
| `AllocatePages` | `:161-172` | only `SetLength` append |
| `Flush` | `189-198` | only `_fileStream.Flush(true)`; dirty blocks / header / WAL checkpoint are TODO comments |
| `VacuumIncremental` / `VacuumFull` | `204-226` | no-ops |
| `MemoryMappedFile` | `85-94` | created when `ScdbOpenMode.MemoryMapped`, stored — never used for a read |

This matches the roadmap's own "In Progress › Legacy `ScdbFile` prototype" entry. **Quick, non-breaking step:**
mark the type (or its unfinished members) `[Obsolete("Unfinished prototype; use SingleFileStorageProvider. …")]`
— the same pattern as `SingleFileDatabase.ExecuteQuery` (`DatabaseExtensions.cs:721,787`) and compile-time
warnings point users at the supported API. **Owner call:** finish it against `BlockRegistry` /
`FreeSpaceManager` / `WalManager`, or remove it in the next major.

### 5.3 What is already right about the API surface

- `SharpCoreDB.Unions` and `SharpCoreDB.Net11` are additive and opt-in; `BuildResult` is deliberately **not**
  retrofitted onto a union (`docs/net11/UNION_TYPES_DESIGN.md`), `QueryResult`/`ExecuteResult`/`ExecuteSQL`
  signatures unchanged.
- The `[Obsolete]` markers that exist carry actionable messages and say why they stay for binary compat
  (`DatabaseOptions.cs:154-157`, `Database.Core.cs:1146`, `DatabaseExtensions.cs:721,787`).
- Version identity is consistent: `AssemblyVersion` stays on `2.3.0.0` (binding identity), `FileVersion` is
  derived from `$(Version)` (`SharpCoreDB.csproj:43-48`).

## 6. Roadmap quick hits / low-hanging fruit (checked against the code)

### 6.1 Roadmap / docs drift — the cheapest wins (zero code risk)

| Where | Says | Reality in the tree |
|---|---|---|
| `ROADMAP.md` › "Clean remaining Native AOT warnings (v2.4)" | B-tree reflection, `.scdb` JSON, `ParseVectorValue` still open | B-tree factory is a closed-generic switch (`BTreeIndexManager.cs:327-330,379-391`); `.scdb` catalog uses `AotJsonSerializer` + `DatabaseCatalogDto` (`SingleFileCatalog.cs:70-72`); vectors go through `AotJsonSerializer` + `float[]` context (`VectorBinaryCodec.cs:256`, `SharpCoreDBAotJsonContext.cs:24`); `IsAotCompatible=true` build emits **0 IL warnings** |
| `docs/net11/GA_RELEASE_NOTES.md:62-67` | "Release blocker — Aspire.Hosting 13.6.4 vulnerable … not patched" | `Directory.Packages.props:36-37` already pins Aspire.Hosting / AppHost **17.0.1** (the v2.2/v2.3 line moved past it) |
| `docs/net11/UPGRADE.md:20-23` | shows `<LangVersion>preview</LangVersion>` | the repo is on `<LangVersion>15.0</LangVersion>` (`Directory.Build.props:36`, every csproj) |

Marking the AOT cleanup done (with the `IsAotCompatible` evidence) and fixing the two stale docs is a
documentation-only PR. **Also recommended as a code guard, not just docs:** add
`<IsAotCompatible>true</IsAotCompatible>` to `SharpCoreDB.csproj` (and the other shipping projects if cheap) so
the analyzer state that is clean today can never silently regress — that is what turns "0 IL warnings" into a
build-enforced fact.

### 6.2 Ranked quick hits

| # | Item | Effort | Why it is low-hanging | Evidence / acceptance |
|---|---|---|---|---|
| 1 | Roadmap + doc sync (§6.1) | minutes | facts already verified | `IsAotCompatible` build = 0 IL warnings |
| 2 | `<IsAotCompatible>true</IsAotCompatible>` in the csproj | minutes | locks in the clean AOT state | build stays 0 IL warnings; CI compiles it every push |
| 3 | `[Obsolete]` on `ScdbFile` (§5.2) | minutes | non-breaking warning pointing to `SingleFileStorageProvider`; owner keeps the finish/remove call | a test asserting the attribute / compile warning, changelog note |
| 4 | Delete dead `RequiresEnhancedParser` (`SqlParser.DML.cs:113-136`) | minutes | no callers; removes a `ToUpperInvariant` trap | build + core suite |
| 5 | Fix `ComputeHashCode` scalar loop (§4.1) | hours | hot path; bit-identical output | checksum pin test + storage suite + write-path gate |
| 6 | GZip/Brotli span encoders (§4.2) | hours–1 day | exact Zstd pattern already in the file; .NET 11 `GZipEncoder`/`BrotliEncoder` with `Reset()` | round-trip + **empty payload** test (new .NET 11 GZip behaviour) + gate |
| 7 | `System.Threading.Lock` for `_engineLock` (§4.4) | minutes | project standard; 1-line type change | core suite; no behaviour change |
| 8 | Build hygiene: nested `Directory.Build.props` import, drop no-op properties, hoist `stackalloc` (§4.6) | minutes | 274 warnings drop without touching code semantics | `dotnet build` warning count; property check |
| 9 | `SearchValues<char>` / `FrozenSet` / `SearchValues<byte>` in parser fast paths (§4.3, §4.5) | hours | candidates; small sets so must be measured, fits P1/P2 | allocation/timing canary red→green; gate |
| 10 | **Backup integrity** (roadmap v2.4: "checksum + test-restore") | 1–2 days | far closer than it sounds: `DatabaseBackupInfo` (`DatabaseBackupService.cs:26-34`) has `SizeBytes` but no hash; restore already reopens the database and reports `Validated` (`DatabaseRestoreInfo:41-49`). Add a SHA-256 per backup payload to the manifest, verify it before replacing the live path, and add an explicit `verifyOnly`/test-restore that restores to a temp dir and opens it | corrupt a byte in a backup → restore refuses with a checksum error; existing backup tests stay green |
| 11 | Sealed-artifact **store** (roadmap `⬜`) | days | *actually already shipped* (§8.4, session 106): `IArtifactStore` / `LocalFileStore` persist components, `ShardWriter.Seal` + `SealedArtifact.PublishManifest` write them, `OpenShard.Open` re-verifies them — docs drift, no code needed | verified shipped; see §8.4 |

### 6.3 Roadmap items that are **not** low-hanging (so they do not get picked by mistake)

- **Storage-level DELETE slot reuse** (v2.5) — touches the storage format, free-space management and durability
  guarantees; the plan already measures it as a careful, gated change.
- **Column-Level Security (v2.5)** — policy + DDL + execution-loop work; no foundation exists yet.
- **Let's Encrypt / ACME (v2.4)** — needs a new third-party dependency (`Certes` or `LettuceEncrypt`), which the
  project policy ("prefer Microsoft-backed packages, avoid prerelease") makes a deliberate owner choice; Kestrel
  wiring + renewal + tests is medium work, not a quick hit.
- **Remote backup targets (Azure Blob / S3 / SFTP) + `SharpCoreDB.Backup` package** — new packages and cloud
  SDKs; medium, after the integrity item (#10) lands.
- **SIMD lane APIs / AVX-VNNI-512 / SVE2** (§4.8) — no target in the code today; wait for an int8 quantiser or
  a shuffle-heavy kernel.
- **PITR / tiering / plan visualizer / SCDMS** — long-term or other repository.

## 7. Appendix — measurements behind this report

### 7.1 Environment

- `dotnet --list-sdks`: includes `11.0.101`; runtime `Microsoft.NETCore.App 11.0.1`; `global.json` pins
  `11.0.100` (`rollForward: latestPatch`).
- Repository state: `master` @ `f35576c6`, clean except two untracked benchmark result JSONs under
  `tests/benchmarks/.../results/`.

### 7.2 Build (engine project)

```
dotnet build src/SharpCoreDB/SharpCoreDB.csproj -c Release -f net11.0 -p:IsAotCompatible=true --no-restore
  → 0 Error(s), 274 Warning(s), 10.72 s
```

Warning codes (each appears twice in the log — compile + analyzer pass): `CS1570` 180, `CS8625` 66, `CS8602` 64,
`CS8604` 46, `CS8601` 44, `CS1573` 24, `CS0419` 16, `CS8600` 14, `CS8603` 10, `CS1574` 8, `CS0169` 8,
`CS0649` 8, `CS8618` 8, `CS8620` 6, `CS0618` 6, `CS0168` 6, `CS8605` 4, `CS8500` 4, `CS9181` 4, `CS8629` 4,
`CA2014` 2, … — **0 `IL2xxx`/`IL3xxx`**.

`dotnet msbuild ... -getProperty:NoWarn,LangVersion,Features,IsAotCompatible,EnableAotAnalyzer,EnableTrimAnalyzer`
(with `-p:IsAotCompatible=true`):

```
NoWarn=1701;1702;1591;SA1101;SA1633;SA1309;S3267;S1135;S1144;S1172;S2325;S1186;S927;S1006;S4144
LangVersion=15.0  Features=;runtime-async=on  IsAotCompatible=true  EnableAotAnalyzer=true  EnableTrimAnalyzer=true
```

### 7.3 Tests

```
tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~Net11'
  → Total: 9, Errors: 0, Failed: 0, Skipped: 0, Time: 1.265 s   (xUnit v3 in-process runner 4.0.4, .NET 11.0.1)
```

### 7.4 Pattern counts over `src/` (`git grep -c`, 880 `.cs` files, ~210 000 lines)

| Pattern | Hits | Pattern | Hits |
|---|---|---|---|
| `SearchValues` | 0 | `FrozenDictionary`/`FrozenSet` | 0 |
| `new Lock(` | 1 | `lock (` | ~700 |
| `params ` | 23 | `params ReadOnlySpan<T>` | 0 |
| `NET11_0_OR_GREATER` | 7 (3 files) | `Zstandard` | 17 (4 files) |
| `extension(` | 1 | `[with(` | 2 |
| `union <Name>` | 3 | `closed class/record` | 1 |
| `field` keyword | 2 | `required` | 982 |
| `ArrayPool` | 157 | `stackalloc` | 92 |
| `unsafe` | 109 | `Dictionary<string, object` | 1297 |
| `ReadOnlySpan<` | 593 | `JsonSerializer.` | 74 |
| `GeneratedRegex` | 15 | `SHA256.HashData` | 18 |
| `Vector256` | 279 | `Vector512` | 214 |
| `Vector128` | 215 | `Avx512` | 106 |
| `AvxVnni`/`Vnni` | 0 | `Sve2` | 0 |
| `System.Numerics.Vector<` | 3 (comments only) | `System.IO.Hashing` | 1 (comment) |
| `new MemoryStream` | 37 (top file `BinaryProtocolHandler.cs` 10) | `IndexOfAny` | 14 |

### 7.5 What this audit did not do

- No code was changed; nothing was packed, published, committed or pushed.
- The Release build was run on the engine project only; the 28 other `src` projects were inspected by grep/csproj
  but not rebuilt for this report (their TFMs and LangVersion were read from their csproj files).
- The AotSmoke **publish** (`-p:PublishAot=true`) was not re-run (it needs the MSVC linker and is a separate
  gate); the AOT claim rests on the analyzer build (`IsAotCompatible=true`, 0 IL warnings) plus the existing
  smoke tool.
- No benchmark/gate run was performed, so every "faster" statement above is a **hypothesis with a named
  measurement**, not a result — per the performance plan's rule, nothing ships until the gate says so.

## 8. Implementation status (2026-12-16, same session)

Quick hits 1–8 from §6.2 are implemented — 1–5 and 7–9 in the sessions that followed (9 in session 103,
6 in the GZip/Brotli follow-up, 8 in the audit session), and 10 (backup integrity) in session 105 (§8.3):

| # | Item | Status | Evidence |
|---|---|---|---|
| 1 | Roadmap + doc sync | ✅ done | `ROADMAP.md` AOT section closed; `UPGRADE.md:22` now `15.0`; `GA_RELEASE_NOTES.md:68-69` resolution note |
| 2 | `<IsAotCompatible>true</IsAotCompatible>` | ✅ done | `src/SharpCoreDB/SharpCoreDB.csproj:32`; build 0 errors / 48 warnings / **0 IL** |
| 3 | `[Obsolete]` on `ScdbFile` | ✅ done | `ScdbFile.cs:26`; test `ScdbFileDeprecationTests` (1/1) |
| 4 | Delete dead `RequiresEnhancedParser` | ✅ done | `SqlParser.DML.cs` (removed); core suite |
| 5 | `ComputeHashCode` scalar loop | ✅ done | `SimdHelper.Operations.cs:39-57`; pinned hashes in `SimdHelperTests` (26/26); standalone probe: 64 B 84.5→78.5 ns, 512 B 662→663 ns, 4 KB 5508→5058 ns (min of 3, warm-up 50 000) |
| 6 | GZip/Brotli span encoders | ✅ done | `BlockCompressor.cs` (`TryCompressGZip`/`GetGZipEncoder`/`TryCompressBrotli`); tests `BlockCompressor_{GZip,Brotli}_*` in `CompressionLevelTests` (85/0); probe GZip 9 632→3 144 B/op (4 KB), 148 040→49 392 (64 KB); Brotli 9 488→3 112, 147 732→49 192, 332→171 µs (4 KB); decompress stays stream-based |
| 7 | `System.Threading.Lock` for `_engineLock` | ✅ done | `Table.cs:262` |
| 8 | Build hygiene (props import, no-op properties, stackalloc) | ✅ done | `src/SharpCoreDB/Directory.Build.props:6`; `SharpCoreDB.csproj:38-41`; `Storage.Append.cs:1352-1353`; engine warnings 274 → 48 |
| 9 | `SearchValues` / `FrozenSet` candidates | ✅ done (session 103) | §8.1 — static `SearchValues<char>` sets, `FrozenSet<string>` with span alternate lookups; probe: `IsKnown` 36 → 0 B/call, `TryCreate` 1,600 → 144 B/call, plain unquote 32 → 0 B/call; follow-up §8.2 — parser cache capacity gates (O(1) Interlocked counter): `FindUnknownCall` 42.6 → 1.77 µs, `TryParse` 23.7 → 1.31 µs |
| 10 | Backup integrity | ✅ done (session 105) | §8.3 — `contentSha256` in the manifest, verified before restore/reconstruct touches live data; `VerifyAsync` / REST `backup/verify` / gRPC `VerifyBackup` / client `VerifyBackupAsync` test-restore; corrupted payload → `BackupIntegrityException` |
| 11 | Sealed-artifact store | ✅ verified shipped (session 106) | §8.4 — `IArtifactStore`/`LocalFileStore` + `ShardWriter.Seal` + `SealedArtifact.PublishManifest` + `OpenShard.Open` already exist; roadmap text was stale, VectorSearch suite 372/0 |

Not touched on purpose: the parser `ToUpperInvariant` copies (P2, structural), `Aes.EncryptKeyWrap` (format change),
SIMD lane APIs / VNNI (no target), memory safety preview (needs `LangVersion preview`).

### 8.1 Audit #9 — parser char-set scans and static keyword/function sets (2026-12-16, session 103)

Implemented on the measured hot paths; the `FrozenSet` conversion was measured before adopting it (its first
`SearchValues`/`FrozenSet` usage in `src/`).

- **Static `SearchValues<char>`** replaces the per-call collection-expression needle arrays:
  `SimpleSelectPlan.ComplexPartChars` (`(),`), `SqlParser.UnquoteTriggerChars` (``[` ``),
  `SqlParser.RealLiteralMarkerChars` (`.Ee`, scalar literal formatting), `Database.Batch` `BareColumnStopChars`,
  `DatabaseExtensions.CollationNameStopChars` (the collation scan also reads the definition as a span instead of
  slicing it), `SingleFileDatabaseBatchExtension.InsertTableNameStopChars` — the INSERT parser also lost its
  `sql.ToUpperInvariant()` full-statement copy (`IndexOf("INTO", StringComparison.OrdinalIgnoreCase)` reads the
  statement directly).
- **`FrozenSet<string>`** built with the same comparer: `SqlScalarExpression.ScalarFunctions` (now
  `OrdinalIgnoreCase`, exposing `IsScalarFunction(ReadOnlySpan<char>)`), `SqlFunctionNames.AnsweredElsewhere` and
  `.Keywords`, `SqlParser.JoinClauseKeywords`, `TableDdlGenerator.LeadingKeywords`, `SqlDefaultClause.StopWords`
  and `.EvaluatedExpressions`, `SqlScalarExpression.SingleRowAggregates`, `VectorFunctionProvider.FunctionLookup`,
  `VectorQueryOptimizer.DistanceFunctions`.
- **`SqlFunctionNames.IsKnown(ReadOnlySpan<char>)`** reads the frozen sets through
  `GetAlternateLookup<ReadOnlySpan<char>>()` so no `ToUpperInvariant` copy is made; `Scan` reads the statement as
  a span, tracks the previous word by offsets (the `AS` test compares a span), keeps the Unicode `char.Is*`
  classification behind ASCII fast paths, and only materialises a word when it is the unknown call it reports.
  `SqlDefaultClause.ReadValueText` and `UnquoteSimpleIdentifiers` use the same span lookups (no `ToString` per
  identifier word).

Measured with `%TEMP%\scdb-a9probe` (before = worktree at `b1b2c434`; allocations deterministic, timings are one
machine, 2 runs each):

| subject | before | after |
|---|---|---|
| `SqlFunctionNames.IsKnown("abs"/"coalesce")` | 36.0 B/call, 96–103 ns/call | **0.0 B/call**, 68–72 ns/call (−~30 %) |
| `FindUnknownCall` (4,096 unique expressions) | 568–570 B/call | **258 B/call** (−54.5 %) |
| `SimpleSelectPlan.TryCreate` (13 tokens) | 1,600 B/call, 2.79–2.83 µs/call | **144 B/call** (−91 %), 1.15–1.21 µs/call |
| `SqlParser.UnquoteSimpleIdentifiers` plain | 32 B/call | **0 B/call** |
| `SqlParser.UnquoteSimpleIdentifiers` bracketed | 408 B/call | **272 B/call** |

`FrozenSet` vs `HashSet` on the 48-keyword `OrdinalIgnoreCase` set (median of 5 alternating rounds, 3 runs):
string `Contains` HashSet 14.9–15.2 vs FrozenSet 16.6–17.7 ns (FrozenSet ~2 ns slower on this small set); span
alternate `Contains` HashSet 17.1–17.4 vs FrozenSet 14.9–15.0 ns (FrozenSet ~2 ns faster). The parser hot paths
use the span lookup, which is where the conversion pays; the small sets that keep string lookups lose <2.5 ns per
lookup and gain an immutable set. `FindUnknownCall`'s wall time is unchanged (~27–32 µs/call) — it is dominated by
the existing `UnknownCallCache` `Count`/clear, not by the scan.

Tests: new `ParserAudit9Tests` (5: case-insensitive membership, scanner rules, unquote rules, simple-SELECT shape)
and `Net11/ParserAllocationTests` (4 canaries: `IsKnown` ≤ 1 B/call, `SimpleSelectPlan.TryCreate` ≤ 400 B/call,
plain unquote ≤ 1 B/call, bracketed unquote ≤ 340 B/call — all above the pre-change figures); core suite
**4,251 / 0 failed / 0 errors / 1 skipped**; `SharpCoreDB.VectorSearch.Tests` **372 / 0**; gate **PASSED on the
first run**, 8/8 capability `ok` — raw INSERT 1.02× · raw READ 1.05× · raw UPDATE 0.63× · raw DELETE 0.77× ·
default INSERT 1.03× · default READ 1.13× · default UPDATE 0.70× · default DELETE 0.98×.

### 8.2 Audit #9 follow-up — the parser cache capacity gate (2026-12-16, session 104)

The audit #9 probe surfaced the next bottleneck in the same files: `SqlFunctionNames.FindUnknownCall` and
`SqlScalarExpression.GetOrAdd` gated their `ConcurrentDictionary` caches with `cache.Count >= CacheCapacity`.
`ConcurrentDictionary.Count` is **O(entries) under every bucket lock** — the codebase already documented this in
`Services/QueryCache.cs` on 2026-09-16 (25.3 µs/statement there). Here the guard ran on every cache miss:

| operation (before) | unique texts | time per call |
|---|---|---|
| `SqlFunctionNames.FindUnknownCall` (paren-only text) | 4,096 | 30.0 µs (the scan of `"("` is nanoseconds) |
| `SqlFunctionNames.FindUnknownCall` (50-char SELECT expression) | 4,096 | 42.6 µs |
| `SqlScalarExpression.TryParse` (expression cache warm) | 4,096 | 23.7 µs first batch / 37.9 µs at capacity |

`ConcurrentDictionary.Count` measured 2.0 µs at 200 entries and **40.3 µs at 4,000 entries**; `TryGetValue` is 52 ns.

Both caches now go through the new `Services/ConcurrentCacheGate.cs`: an `Interlocked`-maintained approximate
entry counter (read with `Volatile.Read`), clear + `Interlocked.Exchange` reset at capacity, `TryAdd` +
`Interlocked.Increment` on add — the same pattern `QueryCache.GetOrAdd` uses. The three scalar-expression caches
(Expression / Condition / Check) each carry their own counter.

Measured after (`%TEMP%\scdb-a9micro`, same box; allocations unchanged — the guard never allocated):
- `FindUnknownCall` over 4,096 unique expressions: **42.6 → 1.77 µs/call (−95.8 %)**; paren-only **30.0 → 0.62 µs/call**;
  cache hit 133 → 109 ns (same path); no-parenthesis early return 6 → 3 ns.
- `SqlScalarExpression.TryParse` over 4,096 unique expressions: **23.7 → 1.31 µs/call (−94.5 %)**; second batch
  against a warm cache **37.9 → 0.95 µs/call (−97.5 %)**. Allocations unchanged (526.8 / 429.4 B/call — the parse
  nodes and the cache entries).

Tests: new `ConcurrentCacheGateTests` (2: hit/miss/null caching; clear-at-capacity + counter reset) and two
boundary tests in `ParserAudit9Tests` (1,100 distinct `FindUnknownCall` texts cross the 1,024-entry clear; 4,200
distinct `TryParse` expressions cross the 4,096-entry clear); core suite **4,255 / 0 failed / 0 errors /
1 skipped**; gate **PASSED on the first run**, 8/8 capability `ok` — raw INSERT 0.95× · raw READ 1.03× ·
raw UPDATE 0.77× · raw DELETE 0.72× · default INSERT 1.02× · default READ 1.16× · default UPDATE 0.73× ·
default DELETE 0.94×.

### 8.3 Audit #10 — backup integrity: manifest checksum, verify-before-restore, test-restore (2026-12-16, session 105)

Roadmap v2.4 ("Backup catalog with integrity verification — checksum + test-restore"), implemented in
`SharpCoreDB.Server.Core` and exposed on REST, gRPC and the client:

- **Manifest checksum**: `DatabaseBackupInfo.ContentSha256` (optional, JSON `contentSha256`) is written by
  `CreateAsync` and the differential/incremental path (`CreateDeltaAsync`): SHA-256 over every payload file under
  the backup's own directory except `manifest.json`, ordered by normalized relative path; each file contributes its
  relative path (UTF-8, `/` separators), a zero byte, its length (int64 little-endian) and the SHA-256 of its bytes
  (`DatabaseBackupService.ComputeContentSha256`). Legacy manifests without the field still load (`null`).
- **Verify before restore**: `RestoreAsync` and `ReconstructAsync` verify the payload — and for a delta every link
  of its chain (base full + deltas) — **before** anything is flushed, replaced or reconstructed; a mismatch raises
  the new `BackupIntegrityException` with the expected/computed digests and the live database stays untouched.
  `DatabaseRestoreInfo.ChecksumVerified` reports whether the chain was hashed and verified (`false` for a legacy
  manifest, which still restores as before — the pinned compatibility test stays green).
- **Verify + test restore**: `DatabaseBackupService.VerifyAsync(databaseName, backupId, testRestore = true)` returns
  `DatabaseBackupVerification(Database, BackupId, Kind, ChecksumPresent, ChecksumVerified, TestRestoreValidated)`.
  With `testRestore` it stages the backup (a copy for a full, a chain reconstruction for a delta) under a unique temp
  path and opens it read-only (`DatabaseInstance`, `IsReadOnly = true`, the live database's layout and encryption
  settings); a failure is reported as `BackupIntegrityException` and the temp path is always deleted.
- **Surfaces**: `GET /api/v1/backup/verify?database=&backupId=&testRestore=true` (safe read — no persistent effect;
  400 `BACKUP_INTEGRITY` on a
  checksum/test-restore failure; restore's 400 also carries `BACKUP_INTEGRITY`), gRPC `VerifyBackup`
  (`VerifyBackupRequest{skip_test_restore}`, `BackupVerification`; `BackupInfo.content_sha256` and
  `RestoreInfo.checksum_verified` added; `GrpcCapabilityContract` + `GRPC_CAPABILITY_MATRIX.md` updated), and the
  client's `VerifyBackupAsync` with typed `BackupVerificationOutcome`, `BackupDescriptor.ContentSha256`,
  `RestoreOutcome.ChecksumVerified` and `BackupIntegrityException` (mapped from gRPC `FAILED_PRECONDITION`).

Tests: `DatabaseBackupServiceTests` +6 (checksum recorded in the manifest; corrupted payload → restore refuses with a
checksum error and the live marker row survives; a corrupted base of a differential chain refuses restore and
reconstruct; healthy verify + checksum-only verify; corrupted verify; legacy manifest reported absent but
test-restores); `GrpcCapabilityContractTests.VerifyBackup_WithAHealthyBackup_ReportsChecksumAndTestRestore`;
`BackupClientTests` verify mapping + `ContentSha256`; `smoke_tests.py` exercises `backup/verify` over REST in the
Compatibility Smoke job. Integration suite **524 / 0 failed**; core suite **4,256 / 0 failed / 0 errors / 1 skipped**
(4,255 + 1 client test); `SharpCoreDB.CI.slnf` build 0 errors; gate **PASSED on the first run**, 8/8 capability
`ok` — raw INSERT 1.02× · raw READ 1.13× · raw UPDATE 0.81× · raw DELETE 0.85× · default INSERT 1.04× ·
default READ 1.05× · default UPDATE 0.78× · default DELETE 0.97×.

### 8.4 Audit #11 — sealed-artifact store: already shipped; docs drift only (2026-12-17, session 106)

The roadmap bullet said "A sealed-artifact **store** (the reader verifies; nothing persists the shards yet)" and the
audit repeated it. Source + tests show the store shipped in the 2.2–2.3 artifact round: this item needed no code,
only the status sync.

- **Store contract + local implementation**: `Store/IArtifactStore.cs` is a range-capable component store
  (`PutComponent`, `GetComponent(path, ByteRange?)`, `HeadComponent`, `Exists`); keys are normalized
  artifact-relative component paths, and the remarks make tenant/scope prefixing the implementation's job rather
  than a content hash. `Store/LocalFileStore.cs` roots it at a directory, re-normalizes every path through
  `ArtifactVerifier.NormalizeComponentPath` (`Resolve`) and reads byte ranges with `FileStream.Seek` + `ReadExactly`.
- **Writing and publishing**: `Artifacts/ShardWriter.Seal(BuildSpec, ArtifactBuildPlan, IArtifactStore)` writes each
  component into the store and returns `SealedArtifact` (manifest + component paths);
  `SealedArtifact.PublishManifest(store)` publishes the canonical manifest (`manifest.json`,
  `ArtifactComponentPaths.Manifest`) **last**, so its presence is the completeness marker. `ArtifactVerifier`
  validates manifest bytes and component SHA-256/length (`VerifyManifestBytes`, `VerifyComponent`).
- **Reading**: `OpenShard.Open(store, artifactId, limits?, capabilities?)` reads the manifest from the store,
  validates it against the artifact id and verifies every component before serving a chunk, lexical/vector-graph
  candidate or probe; a sealed-only (manifest not published) artifact, a truncated component or a lying manifest is
  refused with `ArtifactException`; limits and capabilities are enforced too.
- **Tests** (all on `LocalFileStore` through `ShardTestData`): `ArtifactStoreTests` (local store round-trip + range
  read, traversal refusal), `ShardWriterTests` (11 validation cases), `ShardRoundTripTests` (seal → publish → open,
  sealed-only refusal, tampered/lying manifest refusal, limits, capabilities), `ShardLexicalTests`, `ShardGraphTests`,
  `ShardProbeTests`; `SharpCoreDB.VectorSearch.Tests` **372 / 0 failed** (2026-12-17, session 106).
- **Not part of the store (separate follow-ups)**: a catalog/GC of logical versions, tenant/scope-prefixed store
  implementations beyond the store root, and remote stores (`SharpCoreDB.Backup` / remote backup targets remain
  roadmap items).


### 8.5 READ path follow-up — plan-cache key memoization, closure-free factory, SELECT projection fast path (2026-12-17, session 107)

The audit #9 direction (per-statement parser allocations) reached the READ path next. Probe
`%TEMP%\scdb-readprobe`: warmed indexed point lookup `SELECT * FROM docs WHERE name = @name` (500 rows, 1,000
warm-up + 20,000 measured calls, `GC.GetAllocatedBytesForCurrentThread`; allocations deterministic across runs,
timings on a shared box and indicative only):

| subject (per call) | before | after | change |
|---|---:|---:|---:|
| `ExecuteQuery` param, raw | 1,743.5 B | **1,135.5 B** | −608.0 B (−34.9 %) |
| `ExecuteQuery` param, default (encrypted) | 1,893.9 B | **1,285.9 B** | −608.0 B (−32.1 %) |
| `ExecuteQuery` literal/no-params, raw | 1,264.0 B | **928.0 B** | −336.0 B (−26.6 %) |
| `ExecuteQuery` literal/no-params, default | 1,392.8 B | **1,054–1,072 B** | −23…−24 % |
| `QueryPlanCache.BuildKey` (single param) | 248.0 B, 269–335 ns | **128.0 B**, 112–180 ns | −48.4 % B |
| `GetOrAddPlan` single-param lookup | ≈490 B/op | **0 B/op** | closure + key gone |

- **Plan-cache key memoization** (`Database.PlanCaching.cs`): the key string is a pure function of (normalized
  SQL, command type, parameter name, parameter type); a value-type `PlanCacheKey` shape memoizes it for the
  no-parameter and single-parameter forms (bounded at 1,024 shapes, clear-on-full; multi-parameter unchanged).
- **Closure-free factory** (`QueryPlanCache.GetOrAdd<TState>`): the capturing lambda allocated 96 B (display
  class + delegate) on every lookup before the hit check; the state-passing overload with a static lambda
  allocates nothing on a hit.
- **SELECT projection fast path** (`SqlParser.Core.cs`, `SqlParser.DML.cs`): the simple-SELECT path no longer
  slices/joins the token array per call (`ExtractSelectClause` deleted); `SELECT *` returns the scanned rows
  directly, a single column projects from `parts[1]`, and `ApplySelectListToRows` returns early for `*`.
- `QueryPlanCache.BuildKey`'s single-parameter path dropped `parameters.First()` (boxed enumerator) and uses the
  span `string.Concat` overload — one 128 B string for the 52-char key; key format unchanged.

Tests: new `ReadPlanCacheTests` (6) and `Net11/ReadPlanCacheAllocationTests` (2 canaries: `GetOrAddPlan`
single-parameter ≤ 32 B/op; parameterized `ExecuteQuery` ≤ literal twin + 64 B/op). Measurements and the full
analysis are in `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §8.


### 8.6 Single-file query path follow-up — SELECT plan cache, span dispatch, guarded batch log (2026-12-17, session 108)

Probe `%TEMP%\scdb-sfprobe` (single-file `.scdb`, plaintext, two rows, `GC.GetAllocatedBytesForCurrentThread`):

| subject (per call) | before | after | change |
|---|---:|---:|---:|
| `ExecuteSQL` no-op trigger dispatch | 144.0 B, 3,385 ns | **0.0 B**, 1,827 ns | −100 % B |
| `ExecuteQuery` param point lookup | 207,375.9 B, 358,689 ns | **1,312.0 B**, 3,906 ns | −99.4 % B, −98.9 % time |
| `ExecuteQuery` literal point lookup | 2,744.0 B, 11,848 ns | **1,176.0 B**, 3,302 ns | −57.1 % B, −72 % time |

- **SELECT plan cache** (`DatabaseExtensions.cs`, `SingleFileDatabase.ExecuteSelectInternal`): the plan is built once
  through `QueryPlanCache` (key = `QueryPlanCache.BuildKey(sql, parameters)`, `CachedQueryPlan` from
  `SqlLiteralScanner.SplitStatement`) and executed through `SqlParser.ExecuteQuery(plan, parameters)` — the directory
  storage route. A parameterised template previously fell into `TryExecuteTypedSelect` and re-ran `EnhancedSqlParser`
  + `AstExecutor` per call (207 KB / 359 µs); repeats now hit `SimpleSelectPlan`, non-simple statements reuse the
  tokenized parts, and `EnableCompiledPlanCache = false` keeps the old parser call.
- **Span dispatch** (`SingleFileDatabase.ExecuteSQL`, `ExecuteCatalogDdl`): trimmed span + `OrdinalIgnoreCase` prefix
  checks replace `sql.Trim().ToUpperInvariant()` per statement (144 B per no-op dispatch).
- **Guarded batch log** (`SingleFileDatabase.ExecuteQuery`): the two `WriteBatchLog` interpolations (one with a
  `Substring`) now run only when `SHARPCOREDB_BATCH_LOG` / `SHARPCOREDB_BATCH_LOG_PATH` enables logging.

Tests: new `SingleFileQueryPlanCacheTests` (6) and `Net11/SingleFileQueryAllocationTests` (2 canaries: no-op dispatch
≤ 16 B/op; parameterized lookup ≤ literal twin + 256 B/op). Full analysis in
`docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §9. Still open: single-file single-row `INSERT` via
`ExecuteSQL` (~298 KB, ~1.8 ms per call).


### 8.7 Single-file INSERT / JSON flush follow-up — no per-row clone, owned block buffers, direct write batch (2026-12-17, session 109)

Probe `%TEMP%\scdb-sfinsertprobe` (single-file docs table on the legacy JSON layout, plaintext):

| subject | before | after | change |
|---|---:|---:|---:|
| `SingleFileTable.Insert` autocommit JSON flush | 94,700.7 B; ~966 µs | **19,714.9 B; ~411 µs** | −79.2 % B |
| `ExecuteSQL` single-row INSERT | 271,715.7 B; ~2,199 µs | **57,906.1 B; ~1,194 µs** | −78.7 % B |
| `SingleFileTable.InsertBatch` | 2,140.2 B/row; ~24.7 µs | **778.9 B/row; ~12.0 µs** | −63.6 % B |

- **JSON flush without row clones** (`SingleFileTable.cs`, `SingleFileTableJsonContext.cs`): `FlushCache` cloned
  every cached row into a fresh `Dictionary<string, object?>` (~276 B/row per flush) just to map `DBNull` to
  `null`; `PolymorphicObjectConverter.Write` now writes `DBNull` as `null`, `ToSerializableRow` is removed and the
  snapshot list serializes directly. `FlushCache` computes only the layout it is writing (JSON vs fixed-width).
- **Owned block buffers** (`SingleFileStorageProvider.cs`, `SingleFileTable.cs`): fresh JSON/fixed-width/arena
  buffers are handed over via internal `WriteBlockOwnedAsync` (exact-length fresh arrays skip `data.ToArray()`);
  `WriteBlockAsync` keeps its defensive copy for all other callers.
- **Direct write batch** (`WriteBatchToDiskCoreLocked`): when no block appears twice, writes `op.Data` directly and
  reuses `op.Checksum`, skipping `CoalescedWriteBuffer`'s two full-size copies and a second SHA-256; duplicate
  blocks still coalesce.
- **Lock release in `finally`** (`SingleFileStorageProvider.DisposeAsync`): `_fileLock?.Dispose()` moved to the
  `finally` block so a throwing subsystem cleanup cannot skip releasing the cross-process lock (surfaced as a
  `DatabaseInUseException` on an immediate reopen under parallel test load).

Tests: new `SingleFileFlushRoundTripTests` (2: JSON + fixed-width round-trips through close/reopen with NULLs and
overflow values) and `Net11/SingleFileJsonFlushAllocationTests` (1 canary: ≤ 20,000 B/op for an autocommit
single-row JSON insert). Full analysis in `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §10.
Still open: the O(n) full JSON rewrite per autocommit insert on the legacy layout (batch/transactions remain the
recommended shape).

### 8.8 INSERT stage profile follow-up — hidden `_rowid` ULID allocation (2026-12-17, session 110)

The INSERT phase now has the harness switch `SHARPCOREDB_MAIN_PROFILE_INSERT=1` (mirrors the UPDATE/DELETE
overrides: `Reset` + `Enable` before the phase, `Disable` + `Report()` after it). Running the dual-mode dictionary
arm with it attributed the path: 10 batches × 10,000 rows, raw `validate` 44.3 MB (443 B/row), `validate-only`
25.9 MB (259 B/row), `encode` 18.3 MB (183 B/row), `hash-index` 16.5 MB (165 B/row), `engine-write` 19.1 MB raw /
32.6 MB default (191 / 326 B/row), `row-locate` 6.4 MB (64 B/row), `encode-layout` 0 alloc over 100,000 calls.

- **Cause:** a keyless schema gets the hidden auto `_rowid` (`DataType.Ulid`, `SqlParser.DDL` index 0), so the
  dictionary batch validate loop calls `ResolveAbsentColumnValue(0)` → `GenerateAutoValue(Ulid, 0)` →
  `Ulid.NewUlid()` once per row. The old `NewUlid` created a `RandomNumberGenerator`, copied `ulidBytes.ToArray()`
  and built a `StringBuilder` in `Base32.Encode` per row.
- **Fix:** `Ulid.NewUlid(long)` uses `RandomNumberGenerator.Fill(span)` and the new
  `Base32.Encode(ReadOnlySpan<byte>)` (stackalloc `char` buffer, final string only); `Encode(byte[])` delegates to
  it so the output and public API are unchanged (`src/SharpCoreDB/DataStructures/Ulid.cs`,
  `src/SharpCoreDB/Encoding/Base32.cs`).
- **Measured (same dual-mode profile):** `validate-only` **25.9 → 9.9 MB per 10,000 rows (259 → 104 B/row,
  −60 %)**; `validate` 44.3 → 28.2 MB (443 → 282 B/row); total measured raw stage allocation 899 → 735 B/row.
  Residual 104 B/row is the 26-char string (80 B) plus the `Ulid` record (24 B). `validate-only` time fell
  141 → 77 ms raw / 163 → 57 ms default, but wall/ops/s are noisy on this shared box and no throughput claim is
  made.
- **Tests:** new `Net11/UlidAllocationTests` canary (`Ulid.NewUlid()` ≤ 112 B/call; measured 104 B/call); existing
  `UlidTests`, `LegacyUlidMigrationTests`, `InsertBatchAllocationTests` + new canary **25 / 0**.
- **Still open (same profile):** `encode` 183 B/row, `hash-index` 165 B/row, `engine-write` 191 raw / 326 default
  B/row; `row-locate` 64 B/row was addressed in §8.9. Full analysis in
  `docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md` §11.

### 8.9 INSERT `row-locate` follow-up — presized PK `HashSet` (2026-12-17, session 111)

- **Cause:** the `row-locate` stage (the upfront primary-key probe before the write lock) was 64 B/row in the
  session-110 INSERT profile. Both `Table.ValidateBatchPrimaryKeysUpfront` overloads (`object[][]` and
  `List<Dictionary<string, object>>` in `src/SharpCoreDB/DataStructures/Table.CRUD.cs`) created
  `new HashSet<string>()` with default capacity, so a 10,000-row batch grew the entries/buckets arrays through
  about 11 reallocations before keeping only the final set. The dictionary overload also re-read
  `this.Columns[this.PrimaryKeyIndex]` on every row.
- **Fix:** presize both sets with the batch count (`rows.Length` / `rows.Count`) and hoist `pkColumn` out of the
  dictionary loop. The final entry + bucket arrays remain (~20 B/row); the PK strings are existing references
  (the hidden `_rowid` `Ulid.ToString()` returns its `Value` string), so the growth copies and doubled buckets
  are the whole saving.
- **Measured (same `SHARPCOREDB_MAIN_PROFILE_INSERT=1` dual-mode run):** `row-locate` **6.4 → 1.9 MB over the
  10 batches (64 → 20 B/row, −69 %)** in both raw and default arms (`B/call` 202,176 per 10,000-row batch);
  total measured raw stage allocation 735 → ~691 B/row. `validate`, `validate-only`, `encode`, `hash-index`,
  `engine-write` and `encode-layout` are unchanged.
- **Tests:** targeted `InsertBatch`, `StructuredBatchDml`, `DeferredDeleteIndex` and `UlidAllocationTests`:
  **56 / 0**. Full suite and gate: see the session-111 WORKLOG entry.

### 8.10 INSERT `hash-index` follow-up — inline single position, split duplicate lists (2026-12-17, session 112)

- **Cause:** `HashIndex` stored `Dictionary<object, List<long>>`. In the profiled dictionary `InsertBatch` arm the
  `docs(name)` index holds 10,000 unique names per batch, so every distinct key allocated a `List<long>` (32 B)
  plus its `long[4]` backing array (56 B) — ~88 B/row — to hold one position. The session-110/111 profile charged
  `hash-index` 16.5 MB over the 10 batches (`B/call` 1,725,229 = ~172.5 B/row).
- **Fix (`src/SharpCoreDB/DataStructures/HashIndex.cs`):** a lone position is stored inline as a `long` in
  `Dictionary<object, long> _index`; a key moves to a lazily allocated `_duplicates` dictionary only when a second
  position arrives (`List<long>` capacity 2 on promotion). The dictionary value occupies the same 8-byte slot as
  the old `List` reference, so dictionary growth is unchanged; the removed per-key list + array is the saving.
  `LookupPositions` returns the same copies; `LookupPositionsUnsafe` returns a small `PostingList` read view
  (inline single value or duplicate-list reference) that callers enumerate without allocating. Add, add-batch,
  remove, remove-batch + compaction, rebuild, clear, count, statistics and contains all cover both maps.
- **Measured (same `SHARPCOREDB_MAIN_PROFILE_INSERT=1` dual-mode run):** `hash-index` **16.5 → 8.1 MB over 10
  batches (`B/call` 1,725,229 → 845,229; ~172.5 → ~84.5 B/row, −88 B/row / −51 %)** in raw and default; total
  measured raw stage allocation ~691 → ~603 B/row. Other stages unchanged.
- **`encode` reviewed, no code change:** 18.3 MB is the final exact record arrays (`SerializeRowExact` already
  allocates the exact array once) plus the `List<byte[]>` backing (8 B/row). `IStorageEngine.InsertBatch` takes
  and consumes/retains exact `byte[]` records, so pooling or a contiguous batch API would be an engine-contract
  change, not an allocation fix.
- **Tests:** targeted `HashIndex*`, `InsertBatch`, `StructuredBatchDml`, `DeferredDeleteIndex`, `Collation`:
  **276 / 0** (5 skipped performance/manual cases). Full suite and gate: see the session-112 WORKLOG entry.

### 8.11 INSERT `engine-write` follow-up — buffered-append index via binary search (2026-12-17, session 113)

- **Cause:** inside the batch transaction `Storage.AppendBytes` kept a second per-row overlay,
  `bufferedAppendLookup` (`ConcurrentDictionary<string, ConcurrentDictionary<long, byte[]>>`), so every buffered
  record allocated a dictionary node plus table slots, and `bufferedAppends[path]` started at default capacity
  and grew ~13 times per 10,000-row batch (~52 B/row of growth arrays). Raw `engine-write` measured 19.1 MB over
  10 batches (`B/call` 2,002,416 = 200 B/row); default 32.6 MB (`B/call` 3,415,591 = 342 B/row).
- **Fix (`src/SharpCoreDB/Services/Storage.Append.cs`):** positions in `bufferedAppends[path]` are strictly
  increasing, so the overlay is removed. `TryGetBufferedAppend` binary-searches the ordered list under
  `appendLock`; `ReadBufferedAppends` copies the list under the lock (append order, no `OrderBy`) and yields;
  `HasBufferedAppends` checks the list; `AppendBytes` only appends to the list. `AppendBytesMultiple` initializes
  the file buffer once and calls `EnsureCapacity(fileBuffer.Count + dataBlocks.Count)` under the lock before the
  loop. `bufferWasEmpty` now checks the per-file list count after initialization, so the pre-sized entry does
  not suppress the buffered-timestamp start.
- **Measured (same `SHARPCOREDB_MAIN_PROFILE_INSERT=1` dual-mode run):** raw `engine-write` **19.1 → 2.3 MB over
  10 batches (`B/call` 2,002,416 → 240,302; 200 → 24 B/row, −88 %)**; default **32.6 → 16.8 MB (`B/call`
  3,415,591 → 1,760,723; 342 → 176 B/row, −48 %)**; total measured raw stage allocation ~603 → ~427 B/row. The
  remaining raw 24 B/row is the returned `long[]` offsets (8 B/row) plus the presized tuple list (16 B/row); the
  default-vs-raw delta (~152 B/row) is the per-record ciphertext array the encrypted format requires.
- **Tests:** targeted `BufferedAppend`, `AsyncDurabilityAppend`, `SqlInPlaceUpdate`, `InsertBatch`, `Storage`,
  `OverflowArena`, `Transaction`: **479 / 0** (8 skipped performance/manual cases). Full suite and gate: see the
  session-113 WORKLOG entry.

### 8.12 READ result-row materialization — skip the hidden `_rowid` decode (2026-12-17, session 114)

- **Cause:** the point-lookup READ result (`SELECT * FROM docs WHERE name = @name`) still materialised the hidden
  auto `_rowid` (`Ulid`) as a 26-char string (80 B) plus `Ulid` record (24 B) = **104 B/call**, then `Select`
  stripped it (and the simple-plan direct indexed lookup returned it). Probe: `ExecuteQuery` param raw
  1,135.5 B/call / default 1,285.9; literal raw 928 / default 1,072.
- **Fix:** `Table.DeserializeRowWithSimd`/`DeserializeRow` accept `includeInternalRowId` (default true); when
  false and `HasInternalRowId`, `_rowid` is skipped via `ReadColumnEncodedSize` and the row dictionary is sized
  `Columns.Count - 1`. `Select` passes false through `SelectInternal` (only for single-row hash/PK hits and when
  WHERE/ORDER does not mention `_rowid`; `SelectIncludingRowId` keeps true). `SimpleSelectPlan.SelectColumn`
  tells `TryExecuteSimpleSelect` whether the query explicitly selected `_rowid`; the direct
  `TrySelectIndexedPointLookup` skips the decode on a single-position hash hit, and for multi-position hits
  carries `_rowid` through `DeduplicateByPrimaryKey` then strips it before returning (general-path parity,
  closing the hidden-`_rowid` leak on multi-row simple indexed lookups).
- **Measured (same readprobe, 20,000 calls):** param **1,135.5 → 1,031.5 B/call raw** and **1,285.9 → 1,181.9
  default** (−104 B, −9.2 %); literal **928 → 824 raw** / **1,072 → 968 default**; engine-side direct indexed
  point lookup **864 → 760 B/call raw**. Residual 760 B is the row dictionary (5 entries), string/boxed values,
  result list and record `byte[]`; the public `List<Dictionary<string, object>>` result shape and the
  pooled/streaming read API would be the next structural step.
- **Tests:** two new `AutoRowIdTests` cases (indexed simple-plan `SELECT *` hides `_rowid`; explicit
  `SELECT _rowid` keeps it); targeted AutoRowId/ReadPlanCache/SingleFileQuery/SimpleSelect/QueryPlan suites
  **32 / 0**. Full suite and gate: see the session-114 WORKLOG entry.

### 8.13 Parser P2 follow-up — span DML dispatch and copy-free WHERE/logical/boolean parsing (2026-12-17, session 115)

- **Cause:** `SqlParser.ExecuteInternal` built `parts[0].ToUpperInvariant().TrimEnd(';')` and
  `parts[1].ToUpperInvariant()` for every statement dispatch; `SplitWhereConditions` copied the whole WHERE
  clause to upper case even though it searched it with `OrdinalIgnoreCase`; the connector read in
  `EvaluateWhereLegacy` did `parts[i].Trim().ToUpperInvariant()`; `ParseValue` did `val.ToLowerInvariant()` for
  booleans.
- **Fix (`src/SharpCoreDB/Services/SqlParser.DML.cs`, `SqlParser.PerformanceOptimizations.cs`,
  `SqlParser.Helpers.cs`):** `ExecuteInternal` fast-paths `SELECT` / `INSERT … INTO` / `UPDATE` / `DELETE` with
  `ReadOnlySpan<char>` `OrdinalIgnoreCase` comparisons (rare DDL, PRAGMA and the unsupported-statement error keep
  the original switch and exact wording, including uppercase words); `SplitWhereConditions` searches
  `whereClause` directly; the logical connector uses `AsSpan().Trim()` + `Equals(..., OrdinalIgnoreCase)`;
  `ParseValue` boolean compares `1/true/0/false` with `OrdinalIgnoreCase` (no lower-case copy).
- **Measured (parser probe, `%TEMP%\scdb-parserprobe`, 5,000 `ExecuteSQL("UPDATE t SET name = 'a' WHERE id = 1")`
  calls, same `master` worktree):** **3,008 → 2,984 B/call (−24 B, −0.8 %)** — the statement had an uppercase
  `UPDATE` keyword (no copy) and a lowercase `t` (one 24 B copy saved); a statement with lowercase keywords saves
  both copies. No timing claim; this closes the remaining per-statement `ToUpperInvariant` copies in the hot DML
  dispatch and the WHERE/logical/boolean helpers.
- **Tests:** targeted SqlParser/WHERE/UPDATE/INSERT/AutoRowId suites **167 / 0**. Full suite and gate: see the
  session-115 WORKLOG entry.

### 8.14 API stability gate — PackageValidation on the core package (2026-12-17, session 116)

- **Cause:** the repo had no public-API gate (`ApiCompat` / `PublicApiAnalyzers` / `EnablePackageValidation`
  absent from every props/csproj), so a public signature change or disappearing type could pass PR CI and be
  noticed only by consumers of the 28-package family.
- **Fix:** option 2 of §5.1, scoped to the core package first (`src/SharpCoreDB/SharpCoreDB.csproj`):
  `<EnablePackageValidation>true</EnablePackageValidation>` +
  `<PackageValidationBaselineVersion>2.3.11</PackageValidationBaselineVersion>`. No new NuGet dependency:
  validation is built into the .NET SDK and runs during `dotnet pack` (the `ci.yml` pack job on `master` push).
- **Verified:** clean `dotnet pack -c Release src/SharpCoreDB/SharpCoreDB.csproj --no-restore -o <temp>` with
  the stale RID output dirs moved aside created `SharpCoreDB.2.3.12.nupkg` with no ApiCompat errors against
  2.3.11 (current API is additive vs the baseline). The validator is demonstrably active: a local pack that
  picked up old `bin/Release/net11.0/<rid>/SharpCoreDB.dll` files failed with CP0001/CP0002/CP0003 — those are
  stale local build artifacts, not source; clean checkouts have no RID outputs and pack only `lib/net11.0`.
- **Release bump 2.3.13:** the baseline advanced from 2.3.11 to 2.3.12 — the package that is now the previous
  published version — so the 2.3.13 pack compares against 2.3.12; no source code changed in that bump.
- **Release bump 2.3.14:** the baseline advanced from 2.3.12 to 2.3.13 — the package that is now the previous
  published version — so the 2.3.14 pack compares against 2.3.13; the 2.3.14 API is additive over 2.3.13 (the
  CRUD-parity changes are internal or additive), and no public signature was removed in that bump.
- **Release bump 2.3.15:** the baseline advanced from 2.3.13 to 2.3.14 — the package that is now the previous
  published version — so the 2.3.15 pack compares against 2.3.14; the 2.3.15 API is additive over 2.3.14 (the
  record read cache is internal to `Storage`), and no public signature was removed in that bump.
- **Still open:** roll out package validation (and/or PublicApiAnalyzers with `PublicAPI.Shipped/Unshipped.txt`)
  to the remaining shipping packages once the core gate has proven stable.

