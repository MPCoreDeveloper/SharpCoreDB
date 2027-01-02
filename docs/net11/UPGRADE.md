# SharpCoreDB 2.1.0 — .NET 11 / C# 15

> Branch: `master` · Package version: `2.3.24` (the .NET 11 line was promoted at `2.1.0`; current release is `2.3.24`)

## .NET 11 GA (2026-11-10) — what the GA upgrade changed on this line

- `global.json` pins the **GA SDK** `11.0.100` (`rollForward: latestPatch`); `allowPrerelease` is gone,
  so an RC SDK no longer satisfies the pin. `src/SharpCoreDB/global.json` carries the same pin.
- CI installs `11.0.x` and no longer passes `include-prerelease` — `ci.yml`, `compatibility-smoke.yml`,
  `dependency-submission.yml`, `publish-manual.yml` and `benchmarks.yml` (`ci-net10.yml` is unaffected).
- Runtime Async is enabled **once for every net11.0 project** (see §2) instead of on three projects by
  hand, and its two measured limits are documented there.
- `sdk:11.0` / `aspnet:11.0` in `src/SharpCoreDB.Server/Dockerfile` now resolve to the GA images, which
  carry the runtime that Runtime Async compiles against.

## Unreleased hardening — 2026-12-16

Quick hits from the .NET 11 / C# 15 audit ([`NET11_C15_AUDIT.md`](./NET11_C15_AUDIT.md), §8 has the evidence table):

- **AOT/trim analyzers are enforced in the build.** `src/SharpCoreDB/SharpCoreDB.csproj` sets
  `IsAotCompatible=true` (the engine reports 0 `IL2026`/`IL3050` warnings), and the two properties that never
  existed in the .NET 11 SDK (`TieredPGOOptimize`, `PublishTieredAot`) are removed. The nested
  `src/SharpCoreDB/Directory.Build.props` now imports the repository-root one, so the root `NoWarn` list and
  package pins reach the engine project (its Release build: 274 → 48 warnings, no code change behind the gap).
- **`SimdHelper.ComputeHashCode` is a scalar FNV-1a loop again.** The "AVX2/SSE2/NEON" bodies loaded a vector and
  then read it back per byte with `GetElement`; the output is bit-identical (persisted page checksums stay valid),
  pinned by `SimdHelperTests.ComputeHashCode_MatchesThePinnedFnv1aReferenceValues`, and a standalone probe measured
  0–8 % faster (equal at 512 B). `BufferConstants.SIMD_HASH_THRESHOLD`'s comment no longer claims AVX2.
- **GZip and Brotli blocks compress through the .NET 11 span encoders.** `BlockCompressor.Compress` reuses a
  thread-static `GZipEncoder` (`Reset()`, quality 1/6/9) and calls the one-shot `BrotliEncoder.TryCompress`
  (quality 1/4/11, window 22) into an `ArrayPool` destination sized by `GetMaxCompressedLength`; 4 KB / 64 KB
  blocks allocate 9 632 → 3 144 B / 148 040 → 49 392 B (GZip) and 9 488 → 3 112 B / 147 732 → 49 192 B (Brotli),
  with Brotli ~1,9× faster on 4 KB and ~9 % on 64 KB. Frames stay readable by `GZipStream` / `BrotliStream` and
  the stream decoder; an empty payload round-trips as a valid frame. Decompression stays stream-based, as with
  Zstd.
- **`ScdbFile` (unfinished prototype) is `[Obsolete]`**, pointing at `SingleFileStorageProvider`. Single-file
  `.scdb` storage itself is unaffected and stays a first-class mode — see [`../scdb/README.md`](../scdb/README.md).
- **Internals:** `Table._engineLock` is a `System.Threading.Lock`; the `CA2014` stackalloc in
  `Storage.Append.FlushBufferedOverwrites` is hoisted out of its loop; the dead `RequiresEnhancedParser` helper is
  removed.
- **Backup integrity and the sealed-artifact store:** the roadmap's backup-integrity item shipped in audit #10
  (session 105 — `contentSha256` manifests, verified restore/reconstruct, `VerifyAsync` + REST/gRPC/client
  verify). The sealed-artifact **store** item (audit #11, session 106) was already present (`IArtifactStore`,
  `LocalFileStore`, `ShardWriter.Seal`, `SealedArtifact.PublishManifest`, `OpenShard.Open`) — the roadmap text saying
  "nothing persists the shards yet" was stale; the row is now ticked with test evidence.
- **Still open:** the parser P2 work (`ToUpperInvariant` copies / deferred-span representation) and the
  remaining `SearchValues`/`FrozenSet` candidates (measure first).

## What this is

The 2.1.0 line is **net11.0-only**, built with **C# 15**:

```xml
<TargetFramework>net11.0</TargetFramework>
<LangVersion>15.0</LangVersion>
```

- The **net10.0 / C# 14** line is the **v2.0 stable packages**, parked on `release/v2.0` (e.g.
  `SharpCoreDB` 2.0.0.3) since the 2026-10-10 promotion — see `PROMOTION_TO_MAIN.md` in this folder.
- The two lines are maintained on separate branches. The net11 line never carries a net10.0 target, so
  there is no multi-targeting and no per-target `#if` drift in the shipped assemblies.

## What .NET 11 consumers get

### 1. Native Zstandard compression
`BlockCompressionMode.Zstd` is backed by `System.IO.Compression.ZstandardStream` (native zstd):

- `OptionalCompressionLevel` maps to zstd quality: `Fastest → 1`, `Optimal → 5`, `SmallestSize → 19`.
- A frame checksum is appended (`ZstandardCompressionOptions.AppendChecksum = true`), so corruption is
  detected on read.

### 2. Runtime Async (every net11.0 project, since GA)
Every net11.0 project in the repository compiles with `Features=runtime-async=on`, set **once** in the
repository-root `Directory.Build.targets`: async/await suspends through the runtime instead of through a
compiler-generated state machine per method — cleaner stack traces, lower overhead, and no allocation for
the shape consumers actually write. Opt a single project out with `<UseRuntimeAsync>false</UseRuntimeAsync>`.

Measured on the GA SDK (`11.0.100`), 1.000-call loop:

| Shape | Classic codegen | Runtime Async |
|---|---|---|
| `await` a synchronously-completing `async Task<T>` | 71,4 B/call | **0 B/call** |
| `.GetAwaiter().GetResult()` on the same call (not awaited) | 71,4 B/call | 72,0 B/call |
| compiler-generated `IAsyncStateMachine` types in `SharpCoreDB.dll` | 163 | 2 (async iterators only) |

Two limits are stated rather than glossed over: the win applies to the **awaited** shape (a discarded or
blocking call still materialises the `Task`), and `async IAsyncEnumerable<T>` iterators keep a
compiler-generated state machine at GA — runtime async does not cover them yet.

Canary: `tests/SharpCoreDB.Tests/Net11/RuntimeAsyncCodegenTests.cs` (fails on both facts when the flag is
dropped, e.g. `-p:UseRuntimeAsync=false`). The old `DOTNET_RuntimeAsync` / `UNSUPPORTED_RuntimeAsync`
environment variables are gone.

Reference: <https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime>

### 3. C# 15 API surface (`SharpCoreDB.Net11`, opt-in)
Import `using SharpCoreDB.Net11;` to unlock additive members:

```csharp
using SharpCoreDB.Net11;

TableInfo? docs = db["docs"];                              // extension indexer → TableInfo? (case-insensitive)
List<string> names = Net11Additions.NewList<string>(128);  // collection-expression capacity argument
```

These members are source-gated (`#if NET11_0_OR_GREATER`) and compiled only for net11.0.

### 4. Opt-in union outcomes (`SharpCoreDB.Unions`)
C# 15 union types — GA since 2026-11-10 — exposed as an **additive, opt-in** namespace. Nothing is
retrofitted: `QueryResult`, `ExecuteResult` and every `ExecuteSQL` signature stay byte-identical.

```csharp
using SharpCoreDB.Unions;

QueryOutcome outcome = new QueryFailure("syntax error");

string text = outcome switch
{
    QuerySuccess s => $"rows: {s.Rows.Count}",
    QueryNotFound  => "not found",
    QueryFailure f => $"error: {f.Message}",
};   // exhaustive — dropping an arm is a compile error, which is the whole point
```

`QueryOutcome` (3 cases), `ExecuteOutcome` (rows affected or failure) and `TableLookup` (found or
missing — the shape the C# 15 extension indexer `db["name"]` converts into). Unions are structs and the
case types are `record class`, so equality and deconstruction live on the cases. Values are boxed into
`IUnion.Value`, so a consumer can also inspect one generically. Tests:
`tests/SharpCoreDB.Tests/Net11/UnionOutcomeTests.cs` — the switches there carry no discard arm, so
exhaustiveness is enforced by the compiler rather than asserted at run time.

## Munarium-inspired vector features (also in this RC)

- `DiskAnnIndex` + `DiskAnnConfig` (high-recall ANN), `IVerifiableIndex` with canonical SHA-256
  `ArtifactManifest`, `HybridFusionAlpha`, and the `BuildResult` hierarchy.
- SQL DDL: `CREATE VECTOR INDEX … USING DISKANN`. See `docs/Vectors/DISKANN_SQL_DDL.md` and
  `docs/Vectors/MUNARIUM_INSPIRATION_PLAN.md`.

## What is deliberately NOT in this line yet

| Item | Reason |
|---|---|
| **SIMD Zip / Unzip / Concat / CreateGeometricSequence** | Not applied yet — needs benchmarking against the existing `SimdHelper` AVX-512 → AVX2 → SSE/Neon kernels first. |
| **Broad `[with(capacity: …)]` rewrites** | Would require `#if` gating across shared hot-path code; exposed only through the net11-only helper for now. |

## Consuming the line

```
git fetch origin master
git checkout master
dotnet pack src/SharpCoreDB/SharpCoreDB.csproj -c Release
```

The `.nupkg` carries **only `net11.0` assets** (plus the per-RID assemblies). A project that targets
net10.0 must stay on the `release/v2.0` 2.0 packages.
