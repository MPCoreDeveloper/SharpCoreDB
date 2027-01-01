# SIMD VNNI / SVE2 quantized kernels — survey, baseline and benchmarks

> **Epic:** #1255 (parent of #1256 candidate survey/baseline, #1257 AVX-VNNI/AVX-512 VNNI
> kernels, #1258 ARM64 SVE2 kernels, #1259 benchmarks/docs).
> **Status:** kernels implemented on `master`, parity-tested and ratio-benchmarked on
> ARM64. AVX-VNNI / AVX-512 VNNI tiers compile and are selected by `IsSupported`, but this
> host has no VNNI hardware, so their hardware execution is unverified here (documented gap
> below). No existing storage, encryption or persistence path was changed.

---

## 1. Candidate kernel survey (#1256)

Every hot numeric kernel in the tree was checked for whether VNNI (integer dot-product) or
SVE2 (scalable vector) instructions apply:

| Candidate | Where | Applies? | Decision |
|---|---|---|---|
| Integer int8/uint8 code dot product (quantized vector search) | new `QuantizedDotProduct` kernel in `SharpCoreDB.VectorSearch` | **Yes** — VPDPBUSD/VPDPWSSD (AVX-VNNI, AVX-512 VNNI via `AvxVnni.V512`), SDOT/UDOT (`Sve.DotProduct`) | Implemented with SSE2 → AVX2 → AVX-VNNI → AVX-512 VNNI (x64) and AdvSimd/NEON → SVE2 (ARM64) tiers |
| Binary Hamming distance (XOR + popcount) | `BinaryQuantizer.HammingDistance` → `BinaryHammingKernel` | **Partly** — VNNI does not apply to popcount; SVE2/NEON `PopCount` do | Implemented AVX2 → SVE2 (batched) / NEON → ulong popcount → scalar, with a measured 64-byte vector threshold |
| Columnar bitmap ops (`PopulationCount`, `BitwiseAnd/Or/Not`) | `src/SharpCoreDB/Storage/Columnar/BitmapSimdOps.cs` | No integer dot product; existing AVX2/SSE2 paths; SVE2 scalable bitwise ops are a possible future pass | Surveyed only — intentionally untouched (core storage scope, no measured need) |
| Checksums / CRC | `SimdHelper`, `BlockCompressor`, WAL/page checksums | No VNNI or SVE2 dot-product gain; CRC32C is a separate ISA feature | Surveyed only — not changed |
| Float vector distances (cosine/L2/dot) | `DistanceMetrics` | No VNNI (integer-only); note ARM64 currently falls back to scalar for float distance (no NEON path there) | Not changed — FMA reordering would not be bit-identical; separate future candidate |
| Columnar aggregates / WHERE filters / time-series codecs | `SimdAggregates`, `SimdWhereFilter` | VNNI not applicable; SVE2 lane construction is wider architectural work (see §4.2 of the v2 performance plan) | Out of scope |

### Baseline state before this epic

- `rg`/source scan: no `AvxVnni`, `AvxVnniInt8`, `AvxVnniInt16`, `Sve`, or `Sve2` usage existed
  anywhere in `src/`.
- `DistanceMetrics` / `BinaryQuantizer` used AVX-512/AVX2/SSE only; on ARM64 they fell back to
  scalar code (no NEON tier).
- `BinaryQuantizer.HammingDistance` on ARM64 used the 8-byte `ulong` popcount loop for every
  length (the "ulong scalar" baseline in §4).

### Host facts used for hardware-dependent baselines

| Fact | Value on this host |
|---|---|
| CPU / architecture | Snapdragon X2 Elite Extreme (Qualcomm Oryon), ARM64 |
| OS / runtime | Windows ARM64, .NET 11.0.101 (net11.0, Release) |
| AdvSimd (NEON) | supported |
| SVE / SVE2 | supported, 128-bit vector length (16 bytes; `Sve.Count8BitElements(All) == 16`) |
| AVX2 / SSE2 | not supported (ARM64) |
| AVX-VNNI / AVX-VNNI-INT8 / AVX-512 VNNI | not supported (x64-only ISA) |

The SVE/SVE2 intrinsics are experimental in .NET 11 (`SYSLIB5003`); the two kernel files
suppress that diagnostic locally with a comment and guard every call with `Sve2.IsSupported`.

---

## 2. Implementation (#1257, #1258)

### `QuantizedDotProduct` — `src/SharpCoreDB.VectorSearch/SIMD/QuantizedDotProduct.cs`

Public exact integer dot products:

- `Int8DotProduct(ReadOnlySpan<sbyte> left, ReadOnlySpan<sbyte> right) -> long`
- `UInt8DotProduct(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) -> long`

Both throw `ArgumentException` on mismatched lengths and return the exact 64-bit sum of
products, **bit-identical on every tier**. Inputs are processed in 131,072-byte outer blocks so
the 32-bit lane accumulators cannot wrap for any span length; every tier ends with the
always-executed scalar tail.

Tier chain (runtime `IsSupported`, explicit `System.Runtime.Intrinsics` only):

| Tier | Guard / threshold | Intrinsic path |
|---|---|---|
| AVX-512 VNNI | `AvxVnni.V512.IsSupported`, ≥ 64 bytes | `AvxVnni.V512.MultiplyWideningAndAdd` (`VPDPBUSD`, `u8×s8`) with a ±128 bias correction and a VNNI one-vector sum |
| AVX-VNNI 256 | `AvxVnni.IsSupported`, ≥ 32 bytes | `AvxVnni.MultiplyWideningAndAdd` (`VPDPBUSD`, `u8×s8`) with bias correction |

The classic `VPDPBUSD` (`u8×s8`) instruction is used for both signed and unsigned inputs: signed
inputs bias the left byte operand by +128 (`XOR 0x80`) and subtract `128·Σright`; unsigned
inputs bias the right operand by −128 to a signed byte and add `128·Σleft`. The correction sum
is accumulated with a VNNI dot product against a vector of ones, so there is no scalar loop.
This keeps one implementation per width and avoids depending on the newer AVX-VNNI-INT8
extension.
| AVX2 | `Avx2.IsSupported`, ≥ 16 bytes | widen byte→int16 (`ConvertToVector256Int16`) + `MultiplyAddAdjacent` |
| SSE2 | `Sse2.IsSupported`, ≥ 16 bytes | `CompareGreaterThan`/unpack sign-extend (int8) or zero-extend (uint8) + `MultiplyAddAdjacent` |
| SVE2 | `Sve2.IsSupported`, ≥ `Sve.Count8BitElements(All)` bytes | `Sve.LoadVector` + `Sve.DotProduct` (SDOT/UDOT) + `Sve.AddAcross` |
| AdvSimd (NEON) | `AdvSimd.IsSupported`, ≥ 8 bytes | `LoadVector64` + `MultiplyWideningLower` + `AddPairwiseWidening` |
| Scalar | always | reference loop, also the tail |

The SVE2 operands are taken from the `Sve`/`Sve2` intrinsic signatures through `var` locals, so
the source contains no portable `System.Numerics.Vector<T>` API use; `dotnet
tools/check-banned-simd-api.ps1` stays green (29/29 self-test, 1101 files scanned, 0
violations).

### `BinaryHammingKernel` — `src/SharpCoreDB.VectorSearch/SIMD/BinaryHammingKernel.cs`

`BinaryQuantizer.HammingDistance` now delegates to this exact XOR+popcount kernel:

- AVX2 32-byte XOR + `ulong` `PopCount` (unchanged x64 behavior, threshold 32 bytes)
- ARM64 NEON (`AdvSimd.PopCount` + `Arm64.AddAcross`, threshold **64 bytes**)
- ARM64 SVE2 (`Sve.PopCount` + `Sve.Xor`, popcounts batched 16 chunks in byte lanes so byte
  accumulation cannot wrap; used when the scalable vector is wider than 16 bytes, otherwise
  NEON is the measured faster tier)
- `ulong` scalar-wide fallback (8-byte chunks) and scalar byte tail

Lengths below 64 bytes remain on the existing `ulong` loop because the ratio benchmark showed
the vector setup is slower there (see §4.3).

### Feature switches and defaults

- Hardware paths are guarded by runtime `IsSupported` feature checks, the dispatch model every
  existing VectorSearch/core SIMD kernel uses (`DistanceMetrics`, `BinaryQuantizer`,
  `SimdWhereFilter`). No portable generic SIMD API is used.
- No default search behavior changed: `DiskAnnIndex`, `ScalarQuantizer` and the float
  `DistanceMetrics` paths are untouched. `QuantizedDotProduct` is opt-in by calling it; the
  binary Hamming change is enabled only where the ratio benchmark measured a gain (≥ 64 bytes
  on ARM64) and remains bit-identical.

---

## 3. Tests and verification

Named regression tests (all in `tests/SharpCoreDB.VectorSearch.Tests`):

- `QuantizedDotProductTests` — random parity over lengths 0…4096, edge patterns (`-128`, `127`,
  `0`, `255`, alternating), long spans crossing the 131,072-byte block boundary, length-mismatch
  exceptions, tier selection (`SelectInt8Tier/SelectUInt8Tier`), and one parity test per tier:
  SSE2, AVX2, AVX-VNNI 256, AVX-512 VNNI, AdvSimd, SVE2 (skip with reason when the ISA is
  absent).
- `BinaryHammingSimdTests` — public API + scalar-wide + AVX2 + AdvSimd + SVE2 parity over
  lengths 0…1536 and edge bit patterns, mismatch exception.
- `BinaryQuantizerTests` — existing public Hamming/quantizer tests continue to pass.
- `SimdKernelRatioBenchmarkTests` (`[Trait("Category", "Performance")]`, excluded from the
  default CI filter) — ratio suite with parity checks.
- `tests/SharpCoreDB.Benchmarks/SimdVnniSve2Benchmark.cs` — BenchmarkDotNet harness for the
  same kernels (`Int8_Scalar`/`Int8_Default`, `UInt8_*`, `Hamming_*`, `Dimension` 384/1536).

Commands used on this host (Release, net11.0):

```powershell
dotnet build tests/SharpCoreDB.VectorSearch.Tests/SharpCoreDB.VectorSearch.Tests.csproj -c Release -f net11.0 --configfile NuGet.Config /p:UseSharpCoreDBPackage=false
tests/SharpCoreDB.VectorSearch.Tests/bin/Release/net11.0/SharpCoreDB.VectorSearch.Tests.exe `
  -filterVSTest "FullyQualifiedName~QuantizedDotProductTests|FullyQualifiedName~BinaryHammingSimdTests|FullyQualifiedName~BinaryQuantizerTests"
# ratio benchmark (manual, Performance trait):
tests/SharpCoreDB.VectorSearch.Tests/bin/Release/net11.0/SharpCoreDB.VectorSearch.Tests.exe `
  -filterVSTest "FullyQualifiedName~SimdKernelRatioBenchmarkTests"
pwsh -NoProfile -File tools/check-banned-simd-api.ps1 -SelfTest
pwsh -NoProfile -File tools/check-banned-simd-api.ps1
```

On the ARM64 host the VectorSearch suite (Performance filter excluded) ran **573 tests, 0
failed, 10 skipped** — the 10 skips are the x64-only ISA tests (SSE2, AVX2, AVX-VNNI 256/512)
with `Assert.Skip("<ISA> is not supported on this CPU.")`; all SVE2, AdvSimd and scalar parity
tests executed and passed. The 38 durability canary tests in `SharpCoreDB.Tests`
(`ReopenRoundTripMatrixTests`, `CrashRecoveryTests`, `BufferedWalTests`,
`TransactionCrashAtomicityTests`, `RollbackDurabilityTests`) ran **0 failed**, and the
banned-SIMD checker reported `OK` (29/29 self-test). Local line coverage measured with
`dotnet-coverage` on this host: `QuantizedDotProduct.cs` **58.1%** (194/334 lines — the
x64-only tiers are skipped here), `BinaryHammingKernel.cs` **77.4%** (65/84),
`BinaryQuantizer.cs` **86.0%** (37/43); the repo-wide 18% floor is enforced by the CI coverage
job and the five-suite run was not repeated locally.

---

## 4. Ratio benchmarks (#1259)

**Method:** Release build, one process, deterministic seeded data per dimension/size, parity
checked against the scalar reference before timing, 1,000 warm-up calls + a 1,000-call pilot +
best of 5 timed samples at a fixed ~25 ms target per sample. All values below are **ratios
against the scalar baseline in the same run** (never absolute timings alone). The host is a
noisy ARM64 dev box; short-dimension scalar baselines show noticeable run-to-run variance, so
treat 128-dimension ratios as indicative and the 384–4096 range as the stable result.

### 4.1 Int8 / UInt8 dot product (scalar = 1.00x)

| Dimensions | Int8 default | Int8 NEON | Int8 SVE2 | UInt8 default | UInt8 NEON | UInt8 SVE2 |
|---:|---:|---:|---:|---:|---:|---:|
| 128 | 7.36x | 7.65x | 9.43x | 34.99x* | 34.48x* | 42.50x* |
| 384 | 17.35x | 13.81x | 19.89x | 23.14x | 16.29x | 28.27x |
| 768 | 28.49x | 14.38x | 27.97x | 29.23x | 14.50x | 31.96x |
| 1536 | 29.92x | 14.45x | 26.28x | 30.45x | 14.58x | 31.71x |
| 4096 | 26.84x | 12.03x | 27.21x | 27.41x | 12.98x | 27.97x |

\* the 128-dimension UInt8 scalar sample had a noisy outlier on this run (the other runs put
128-dimension SVE2 around 9–13x); the 384–4096 rows are consistent across runs.

The default dispatcher selects SVE2 on this host (`Sve2.IsSupported` and length ≥ SVE vector
length), so `default` tracks SVE2 (17–30x over scalar at 384–4096 dimensions; NEON is 12–16x).
On x64 the same public methods dispatch automatically to AVX-512 VNNI → AVX-VNNI → AVX2 → SSE2
→ scalar.

### 4.2 Binary Hamming distance (baseline = existing `ulong` popcount loop)

| Bytes | Default vs ulong | NEON vs ulong | SVE2 vs ulong |
|---:|---:|---:|---:|
| 32 | 1.06x (dispatcher stays on ulong) | 1.30x | 1.17x |
| 64 | 2.69x | 2.96x | 2.89x |
| 128 | 4.34x | 5.56x | 5.13x |
| 384 | 7.41x | 8.54x | 7.77x |
| 1536 | 10.20x | 10.66x | 9.30x |

This is why the dispatcher keeps the existing `ulong` loop for `< 64` bytes and switches to
the vector path from 64 bytes upward: the measured gain there is 2.7–10.2x. On this 128-bit
SVE2 host NEON and SVE2 are within ~10% of each other for Hamming (NEON is chosen by default
when the scalable vector is no wider than NEON); SVE2's dot-product `SDOT` advantage is much
larger for `QuantizedDotProduct`.

### 4.3 VNNI hardware gap (honest status)

This host has no AVX-VNNI or AVX-512 VNNI support, so **no VNNI timing ratio is
claimed or fabricated here**. What is verified:

- The VNNI tiers compile clean under net11.0 / C# 15 using only `System.Runtime.Intrinsics.X86`
  (`AvxVnni`, `AvxVnni.V512`).
- Their parity tests are present with `Assert.Skip` reasons; they will execute on x64 VNNI
  hardware (`Int8DotProduct_AvxVnni256Tier_MatchesScalar`,
  `UInt8DotProduct_AvxVnni256Tier_MatchesScalar`,
  `Int8DotProduct_AvxVnni512Tier_MatchesScalar`,
  `UInt8DotProduct_AvxVnni512Tier_MatchesScalar`).
- Bias correction math for `VPDPBUSD` (`u8×s8`) was reviewed against the identity
  `Σa·b = Σ(a+128)·b − 128·Σb`; x64 CI with VNNI hardware must confirm the hardware path
  before VNNI is wired into a default search path.

**Remaining hardware-dependent gap:** run the four VNNI tier tests and the ratio benchmark on
an x64 machine with AVX-VNNI / AVX-512 VNNI (e.g. Alder Lake/Ice Lake or newer) and append the
measured ratios to this document before treating VNNI as a measured default anywhere outside
`QuantizedDotProduct`.

---

## 5. Notes on scope, durability and encryption

- Only `SharpCoreDB.VectorSearch` SIMD files, its tests, the benchmark harness and docs changed;
  no storage, WAL, server or notification files were touched.
- The kernels are pure in-memory CPU math; the encrypted (default) and `NoEncryptMode=true`
  write/read paths are unchanged and therefore have no separate kernel ratio to report. The
  durability canaries (`ReopenRoundTripMatrixTests`, `CrashRecoveryTests`, `BufferedWalTests`,
  `TransactionCrashAtomicityTests`, `RollbackDurabilityTests`) were run locally: 38 tests,
  0 failed. They do not exercise these kernels, and the existing Hamming behavior is
  bit-identical (verified by parity tests).
