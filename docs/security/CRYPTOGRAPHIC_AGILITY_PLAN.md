# Cryptographic Agility and Hybrid Cryptography — Research and Implementation Plan

**Status:** Implemented — P1 (suite registry/policy/adapters), P2 (CryptoBootstrap/v3 + `.crypto`), P3 (swap/migration/revocation), P4 (hybrid wrap/signatures), P5 (PHC user hashes, JWT `kid`, TLS 1.3 default); owner decisions on default switch/auto-upgrade timing remain  
**Date:** 2026-12-17  
**Baseline reviewed:** `v2.3.13` (`7d6b6e23`)  
**Scope:** `SharpCoreDB` at-rest formats, key wrapping, backups, user credentials, server authentication and signing surfaces  
**Related:** [`../scdb/ENCRYPTION.md`](../scdb/ENCRYPTION.md), [`../DATABASE_FILES.md`](../DATABASE_FILES.md), [`../scdb/PRODUCTION_GUIDE.md`](../scdb/PRODUCTION_GUIDE.md)  
**Origin:** raised in a presentation by **HSV Consulting — https://www.hvs-consulting.de/** on
cryptographic agility and hybrid cryptography, explaining why it is urgent now with AI attack
vectors: AI-assisted discovery, code/protocol analysis, fuzzing and exploit generation shorten
the window from a weakness becoming known to it being exploited, on top of harvest-now-decrypt-later
and the post-quantum transition. The response must be a fast policy/suite swap and migration,
not a storage rewrite. Tracked in [#767](https://github.com/MPCoreDeveloper/SharpCoreDB/issues/767).

## 1. Executive summary

SharpCoreDB's current at-rest cryptography is sound today: AES-256-GCM, PBKDF2-HMAC-SHA256
with 600,000 iterations and a 32-byte salt, per-instance GCM nonce prefixes, envelope encryption
on single-file `.scdb`, and crash-safe key rotation. The weakness is not the primitive — it is
that the primitive is **hard-wired into the code and the on-disk formats**. There is no cipher
suite identifier, no algorithm registry, no policy that can revoke a suite, and no way to move a
user's database to a different AEAD, KDF or key-wrap scheme without changing storage code.

The goal of this plan is to make algorithms **data, not architecture**:

1. A database file records which algorithms protect it, in a versioned, authenticated bootstrap,
   using numeric suite IDs from a closed registry.
2. Every encryption call goes through a suite interface; adding or retiring an algorithm should
   not touch storage, WAL, page or SQL code.
3. A `CryptoPolicy` controls what may be read, what is written by default, and what is revoked.
   Unknown or revoked suites fail closed with an actionable error.
4. Existing databases (v2.3.13 and earlier) remain readable; migration to a new suite is an
   explicit, crash-safe, resumable operation with a backup and verification, and can later be
   automated behind an opt-in policy.
5. Hybrid cryptography is added where it changes the security argument: hybrid **key wrapping**
   (`ML-KEM-768 + ECDH P-256` → HKDF-SHA256 → KEK) and hybrid **signatures**
   (`CompositeMLDsa` / dual classical+ML-DSA) for backups and manifests. Symmetric data
   encryption stays AES-256-GCM (or a successor AEAD chosen through the registry); the DEK
   envelope makes changing the wrapping/KDF layer O(1).
6. A **swap test** proves all of this by creating data under suite A, switching policy to suite B,
   reading old data, migrating crash-safely, revoking A (simulating a broken algorithm), and
   verifying that only B opens the migrated database while the legacy fixture still fails closed.

The plan is split into five implementation PRs (Section 7), starting with a no-wire-change
abstraction layer so the existing format and public API stay intact while the seams are put in.

## 2. What "cryptographic agility" means here

### 2.1 Threat model and failure scenarios

| Scenario | Current exposure | Target property |
|---|---|---|
| AES-256-GCM has a practical break (cryptanalysis, implementation bug, side channel) | Every frame, page and wrapped DEK uses it; replacing it means editing all storage and format code | Register suite B, migrate data through a policy-driven rewrite; A can be revoked when the window closes |
| PBKDF2-HMAC-SHA256 or a fixed 600k iteration count becomes too weak | KDF and iteration count are baked into `ICryptoService`, `AesGcmEncryption` and the header layout | Per-wrap KDF suite + parameters; password re-wrap is O(1), no data rewrite |
| SHA-256 / signatures / key exchange fall to a quantum or AI-assisted attack | Signatures are not used for backups/manifests; server auth is SHA-256/HMAC; tenant keys are plain configuration strings | Hybrid KEM wrap and hybrid signatures; hash suite enumeration; OS TLS 1.3 with PQC-hybrid groups where available |
| Harvest-now-decrypt-later | Data at rest is protected by a 256-bit symmetric key (Grover ~128-bit); the weak points are password KDF and any future public-key wrap | Keep 256-bit symmetric keys; make wrap/signature algorithms pluggable and hybrid |
| A file is crafted with an unknown or downgraded suite | No suite identifier exists to confuse, but adding one naively could introduce algorithm-confusion/downgrade bugs | Closed numeric allowlist, AAD binds suite + file + context, unknown/revoked suite fails closed |
| A migration is interrupted mid-rewrite | Current rekey/vacuum patterns are crash-safe, but no generic migration API exists | Temp-file/directory rewrite, fsync, atomic swap, backup preserved, resumable checkpoints |
| Old clients read a migrated file incorrectly | A new format must not be misread by old code | Format version bump only when v3 is selected; old readers reject it deterministically before touching data |

### 2.2 Hybrid cryptography: where it applies

Hybrid cryptography combines a classical algorithm and a post-quantum algorithm so the
construction is at least as strong as the stronger component (assuming a standard, correctly
implemented composition). It is not a replacement for symmetric AEAD on local files:

- **Data encryption (local at rest):** AES-256-GCM remains the default. A 256-bit symmetric key is
  considered quantum-resistant at ~128-bit against Grover; the real risks are a structural break
  in AES-GCM, implementation bugs, and weak password derivation. Agility lets us swap the AEAD
  if that changes; hybrid wrapping does not make a weak password stronger.
- **Key wrapping / recipients:** a DEK can be wrapped by multiple recipients. A password wrap uses
  a password KDF; a server/KMS/recovery wrap can use a **hybrid KEM**: `ML-KEM-768` +
  `ECDH P-256`, combined through HKDF-SHA256 with domain separation, then used as a KEK to
  AES-256-GCM-wrap the DEK. Both shared secrets must be present and valid; compromise of one
  algorithm family alone does not recover the DEK.
- **Signatures / authenticity:** backup manifests, migration journals and optional server-issued
  statements can use **hybrid signatures**: .NET 11's `CompositeMLDsa` where the platform supports
  it, or an explicit dual-signature envelope (`ML-DSA-65` + `ECDSA P-256`) verified with both.
  Existing unkeyed `ContentSha256` fields remain as integrity checks for old readers; new
  manifests add a versioned signature block.
- **Transport:** do not reimplement TLS. Keep certificates and TLS termination in the OS/ASP.NET
  stack, require TLS 1.3 where policy allows, and document that PQC-hybrid key exchange is
  supplied by the platform TLS provider when available.
- **Server identity and user credentials:** versioned password hashes (PHC-style parameters, not
  a bare SHA-256 hex), JWT signing-key rotation with `kid`, and a documented migration path for
  configured users; optional hybrid-signed API tokens/manifests where the token format allows
  custom verification, without inventing non-standard JWT algorithms.

### 2.3 Non-goals and guardrails

- No custom cryptographic primitives or home-made hybrid combiner. Use .NET 11 built-ins
  (`AesGcm`, `ChaCha20Poly1305`, `MLKem`, `MLDsa`, `CompositeMLDsa`, `ECDiffieHellman`,
  `HKDF`, `Rfc2898DeriveBytes`) and standard KEM-combiner construction (NIST SP 800-56C-style
  two-step derivation with explicit domain separation).
- No silent fallback to a weaker suite when a suite is unknown, unsupported or revoked.
- No algorithm names parsed from untrusted files; only closed numeric IDs with fixed parameters.
- No breaking changes to public APIs in 2.x/3.x; legacy types remain adapters and the existing
  `PackageValidation` gate (baseline 2.3.12 at the time of writing) guards the public surface.
- No automatic destructive rewrite on read-only open, and no removal of legacy read support
  without a major-version deprecation window.

## 3. Current state — what exists and where it is hard-wired

The inventory below is from the v2.3.13 tree. File/line references are starting points for the
implementation PRs.

### 3.1 Single-file `.scdb`

| Area | Current implementation | Agility gap |
|---|---|---|
| Header | `Storage/Scdb/ScdbStructures.cs` — 512-byte `ScdbFileHeader`; `EncryptionMode` 0/1/2, `EncryptionKeyId` u16, `KdfAlgorithm` 0/1, `KdfSalt[32]`, `WrappedDek[60]`, `KdfIterations`, 134 reserved bytes | `EncryptionMode` is a scope (none/block-only/full), not an algorithm ID. The wrapped DEK is a fixed 60-byte AES-GCM blob; no variable-length wrap, no suite/KDF parameters, no multi-recipient wraps |
| Key resolution | `Storage/SingleFileStorageProvider.cs` `ResolveDataEncryptionKey`, `InitializeKeyBundle`, `ChangeEncryptionPasswordAsync`, `RotateEncryptionKeyAsync` | Hardcodes PBKDF2-HMAC-SHA256 + AES-256-GCM wrap; password change rewraps in place (good); full rekey rewrites to temp + atomic swap (good pattern to reuse) |
| AEAD frames | `Services/AesGcmEncryption.cs`, `Services/CryptoService.cs` — `[nonce(12)][cipher][tag(16)]`, 8-byte random prefix + 4-byte counter, 2^32 cap | Concrete `AesGcmEncryption` type; `ICryptoService` returns it (`GetAesGcmEncryption`); no suite ID in any frame; fixed 28-byte overhead assumption leaks into WAL/page geometry |
| WAL/pages | `Storage/WalManager.cs`, `ScdbStructures.cs` comments (4096-byte slot, payload capped at 3972 B for GCM overhead), `Core/File/DatabaseFile.cs` (`StoredPageSize = 4096 + 28`), `Core/File/PageEncryption.cs` | Overhead, nonce size and tag size are constants of AES-GCM rather than properties of a suite; `PageEncryption` AAD binds page size/page ID/key length but not suite ID/file ID |
| Probe/tooling | `Storage/DatabaseProbe.cs` reads `EncryptionMode` and `IsEncrypted` | Cannot report suite/KDF/capabilities; must be extended for v3 bootstrap metadata |

### 3.2 Directory (multi-file) layout

| Area | Current implementation | Agility gap |
|---|---|---|
| Master key | `Database/Core/Database.Core.cs` `GetDatabaseSalt` (`.salt`, 32 B) → `CryptoService.DeriveKey(masterPassword, dbSalt)` (PBKDF2-SHA256 600k) | No data-encryption-key indirection; password change requires a full logical rewrite (`DatabaseFactory.Password.cs` `ReEncryptDirectoryDatabase`). No suite metadata file to migrate |
| File/record encryption | `Services/Storage.ReadWrite.cs`, `Storage.Append.cs`, `Storage.PageCache.cs`, `Storage.ReadEncryption.cs` — every file/record encrypted with the same derived master key, raw `[nonce][cipher][tag]` frames | One key across all files; no per-file key separation or file-path AAD; no envelope DEK; no suite IDs; legacy whole-file double-encryption repair exists as a special case |
| Optimization duplicates | `Optimizations/BufferedAesEncryption.cs`, `Optimizations/InsertOptimizations.cs` (`BufferedAesEncryption` nested class) instantiate `AesGcm` directly | A suite swap would have to update these separately; need one `BufferedAead` helper over the suite interface |
| User store | `Services/UserService.cs` — per-user 16-byte salt, `ICryptoService.DeriveKey`, `UserCredentials { Hash, Salt }` | Credential hash has no algorithm/iteration/version fields; a KDF change cannot rehash users per-login without a schema extension |

### 3.3 Server, backups and auxiliary surfaces

| Surface | Current implementation | Agility gap |
|---|---|---|
| Tenant keys | `SharpCoreDB.Server.Core/Security/TenantEncryptionKeyProvider.cs` (`ITenantEncryptionKeyProvider`, config map) + `TenantEncryptionKeyRotationService.cs` | Key material is configuration strings passed as passwords; no recipient wrap/hybrid key reference; directory-mode rotation is catalog-reference-only (documented limitation) |
| Configured users | `SharpCoreDB.Server.Core/Security/UserAuthenticationService.cs` — bare `SHA256(password)` hex comparison | Unsalted SHA-256 is unsuitable for password storage; needs versioned PHC-style hash (PBKDF2/approved KDF) with legacy acceptance + transparent rehash |
| JWT | `SharpCoreDB.Server.Core/Security/JwtTokenService.cs` — HMAC-SHA256 with configured secret, no `kid`/rotation | Key rotation and optional asymmetric/hybrid verification path; keep standard JWT algorithms only |
| TLS | `ServerConfiguration.SecurityConfiguration` — certificate paths, `MinimumTlsVersion = Tls12`, mTLS CA mapping | Policy bump to TLS 1.3 where possible; rely on OS PQC-hybrid groups; document capability probe |
| Backups | `Database/DatabaseFactory.Backup.cs` (`LogicalCopy`/`Snapshot`), `Server.Core/Tenancy/DatabaseBackupService.cs` (`ContentSha256`) | No signed manifest; snapshot copies raw encrypted file (suite travels with file); logical copy creates target with caller password; need suite selection and signed manifest |
| Index artifacts | `Storage/VectorIndexArtifact.cs` — `FormatVersion=1`, 32-byte SHA-256 fingerprint + opaque payload | Fingerprint hash is implicit SHA-256; payload is protected by the database layer but has no independent suite/version envelope |
| Tests | `AesGcmEncryptionNonceTests`, `EncryptionCryptoTests`, `SingleFileEncryptionTests`, `SingleFilePasswordEncryptionTests`, `PageEncryptionAadTests`, `DatabaseFileTests`, `EncryptionCoverageTests`, `ParallelRecordEncryptionTests`, `NoEncryptionTests`, AOT smoke | All pin AES-GCM/PBKDF2 only; no golden legacy fixtures under a suite registry, no swap/migration/revocation tests, no hybrid tests |

### 3.4 Platform capability check (.NET 11)

The .NET 11 reference pack on this machine (`Microsoft.NETCore.App.Ref 11.0.1`) exposes
`System.Security.Cryptography.MLKem`, `MLDsa`, `SlhDsa`, `CompositeMLDsa`, `MLKemAlgorithm`,
`CompositeMLDsaAlgorithm`, `ChaCha20Poly1305`, `AesGcm`, `AesCcm`, `HKDF` and `Rfc2898DeriveBytes`.
`MLKemCng`/`MLKemOpenSsl` (and the corresponding ML-DSA types) indicate capability depends on the
OS crypto provider; every hybrid suite must be guarded by a runtime capability probe and tested
on all three CI OSes. No new third-party cryptography package is required for the first hybrid
steps.

## 4. Target architecture

### 4.1 Suite registry and policy

Introduce additive cryptography types in `SharpCoreDB.Services.Cryptography` (names are
proposals; the implementation PR decides the exact public surface):

```csharp
public enum AeadSuiteId : byte { Aes256GcmV1 = 1, ChaCha20Poly1305V1 = 2 }
public enum KdfSuiteId : byte { Pbkdf2Sha256V1 = 1, Pbkdf2Sha512V1 = 2, HkdfSha256V1 = 3 }
public enum KeyWrapSuiteId : byte { Aes256GcmWrapV1 = 1, HybridMlKem768EcdhP256WrapV1 = 2 }
public enum SignatureSuiteId : byte { EcdsaP256Sha256V1 = 1, CompositeMlDsa65EcdsaP256V1 = 2 }
public enum HashSuiteId : byte { Sha256V1 = 1, Sha512V1 = 2 }
```

- Role interfaces: `IAeadSuite` (`NonceSize`, `TagSize`, `MaxOverhead`, `Encrypt`, `Decrypt`,
  `IsSupported`), `IKdfSuite` (`DeriveKey` with a typed parameter record), `IKeyWrapSuite`
  (`Wrap`, `Unwrap`, capability check), `ISignatureSuite` (`Sign`, `Verify`), `IHashSuite`.
  The registry maps numeric IDs to singletons and exposes a closed `TryResolve`/`Require` API;
  unknown IDs are an error, never a dynamic load.
- `CryptoPolicy` (immutable record): `AllowedReadSuites`, `WriteSuite`, `RevokedSuites`,
  `AllowRevokedForMigration`, `RequireHybridWrap`, `MinKeyBits`, `AutoUpgradeOnOpen`
  (default false until proven), plus optional suite-specific settings. Configured via
  `DatabaseOptions.CryptoPolicy`, server configuration and environment; a file can never select
  a suite outside the policy allowlist.
- Compatibility: keep `ICryptoService` and `AesGcmEncryption` as legacy adapters. Add internal
  suite operations and additive public APIs; `GetAesGcmEncryption` stays for consumers but
  internally delegates to the suite. PackageValidation catches any accidental signature removal.
- Hot path: resolve the suite once per key/file (`CryptoContext`), cache per-thread cipher
  handles as today, and dispatch through a sealed wrapper with no per-record reflection or
  dictionary lookup on the encrypt/decrypt path. `BufferedAesEncryption` becomes a generic
  `BufferedAeadEncryption` over `IAeadSuite`.

### 4.2 Key hierarchy and envelopes

Both layouts move to an explicit **data-encryption-key (DEK) + key wraps** model:

```text
Password ──KDF(salt, params)──► KEK ──AES-GCM wrap──► wraps DEK      (wrapSuite 1)
Hybrid recipient ──ML-KEM-768 + ECDH P-256 + HKDF-SHA256──► KEK ──wrap──► wraps DEK (wrapSuite 2)
KMS / tenant provider ──resolve key──► wrap key ──wrap──► wraps DEK
DEK ──HKDF-SHA256(info = "scdb-dir-v3:" + fileId + relativePath)──► per-file key
```

- Each wrap entry stores its own `wrapSuiteId`, optional KDF/suite parameters, recipient
  fingerprint and variable-length wrapped key. One file can have several wraps (password,
  recovery key, server recipient, tenant KMS); all unwrap the same DEK.
- Password change replaces only the password wrap: **O(1)** for single-file *and* directory
  layouts (directory gains this; today it does a full logical rewrite).
- Adding a recovery/server recipient or changing KDF parameters is O(1) as well. Rotating the
  DEK or changing the AEAD re-encrypts data via the crash-safe migration API.
- Raw-key `DatabaseOptions.EncryptionKey` remains supported as a legacy input; it is converted
  to/represented as a DEK in the new format without exposing it in the bootstrap.

### 4.3 Wire formats

**Single-file `.scdb` — format v3 (opt-in new files; v1/v2 remain readable):**

- Keep the 512-byte prefix so tools still find `Magic` and `FormatVersion` without a password.
  v3 sets `FormatVersion = 3`, `HeaderSize = 512`, a new feature flag `FEATURE_CRYPTO_BOOTSTRAP`,
  and `EncryptionMode = 3` (agile bootstrap-managed).
- Reserved header bytes hold a fixed offset + length + checksum for a plaintext
  `CryptoBootstrap` record placed immediately after the header (`offset = 512`, variable length;
  data offsets start after it). The bootstrap has magic `SCCB`, version, random 16-byte `FileId`,
  active suite IDs, key ID and the wrap list; it is length-prefixed/TLV so it can grow for
  ML-KEM ciphertexts and signatures. It contains only public material and wrapped keys —
  never a plaintext DEK.
- Every wrap's AEAD covers the bootstrap bytes as AAD; every encrypted frame's AAD binds
  `formatVersion || suiteId || keyId || fileId || frameKind || region/page/record context`.
  A modified suite ID, key ID, file ID or page ID fails authentication.
- v3 encrypted frame: compact header (`frameVersion u8`, `aeadSuiteId u8`, `keyId u16`,
  context/page or record id as needed) + suite-defined nonce + ciphertext + tag. Overhead
  comes from the suite (`IAeadSuite.MaxOverhead`); WAL slot payload caps, page geometry and
  buffer sizing are computed per suite and validated, not hard-coded to 28 bytes.
- Old binaries see `FormatVersion = 3` (not 1/2) and reject the file before reading data — a
  deterministic, fail-safe downgrade boundary. v1/v2 files keep the legacy header/frames and
  are handled by the legacy adapter through the same suite interface.
- `DatabaseProbe.Identify` reads the bootstrap (without a password) and reports format version,
  suite/KDF IDs, wrap count and capability/availability, so tools and migration runbooks can
  tell what a file needs.

**Directory layout:**

- Add a plaintext `.crypto` bootstrap file (same `CryptoBootstrap` record) beside the database
  files; `.salt` stays for legacy databases and is kept as a backup after migration.
- Per-file keys are derived with HKDF-SHA256 from the DEK using the file ID and the file's
  relative path as context; the path is also bound in frame AAD, so swapping two encrypted
  files or renaming one fails authentication.
- New directories use the envelope from creation; legacy directories using `.salt` remain
  readable and upgrade through a crash-safe rewrite.
- Remove the duplicate whole-file double-encryption special case for v3 (the bug stays repaired
  by the legacy reader path only).

### 4.4 Migration, compatibility and user experience

- **Read compatibility:** default policy reads all allowed built-in suites plus legacy v1/v2
  adapters. Legacy files open with the current API and existing passwords without user action.
- **Default writes:** keep the legacy AES-256-GCM + PBKDF2 suite as the default in 2.x/3.x so
  older clients can still read newly created files; a future major version can make the v3
  suite default. Users can opt into `CryptoPolicy.WriteSuite` earlier.
- **Explicit upgrade API (additive):**
  - `CryptoInfo GetCryptoInfo()` — active/additional suites, KDF, key ID, wraps, capabilities.
  - `Task<CryptoMigrationResult> UpgradeCryptoSuiteAsync(CryptoSuiteId target, CryptoMigrationOptions options, CancellationToken ct)` —
    re-encrypt the database under `target` with the selected dry-run/backup/verify options.
  - Existing `ChangeEncryptionPasswordAsync`, `RotateEncryptionKeyAsync` and
    `DatabaseFactory.ChangePassword` keep their contracts and accept an optional target suite.
  - `DatabaseFactory.CreateBackup(..., CryptoPolicy? targetPolicy)` lets a backup be created
    directly in the target suite; snapshots keep the source suite and record it in their manifest.
- **Crash-safe migration (single file):** open exclusively under the write lock; flush/checkpoint;
  write a temp file with the v3 bootstrap and target suite; copy every block plus block registry,
  FSM, WAL and overflow data under a fresh/target DEK; fsync; verify counts/schema/checksums by
  opening the temp file under target policy; atomically move original to `.backup` and temp into
  place; keep `.backup` until caller cleanup/retention. A failure leaves the original untouched
  and deletes or resumes the temp file.
- **Crash-safe migration (directory):** same principle using a sibling temp directory, logical
  copy/re-encryption of every file (including `meta.dat`, WAL, users, tables, vector artifacts),
  write `.crypto`, fsync, verify by reopening, then swap directories with the existing retry
  helper (`MoveDirectoryOrThrow` / `DirectorySwapRetryTests` pattern); `.salt` and original files
  remain until success.
- **Phase 2 / online migration (optional after the offline path is proven):** with per-frame suite
  IDs in v3, reads can use mixed suites while new writes use the target suite; a checkpointed
  background rewriter drains old frames. This is the answer for multi-GB databases that cannot
  pause for a full rewrite; the offline atomic path stays the default and the recovery fallback.
- **Automatic migration:** `AutoUpgradeOnOpen` is opt-in while the path proves itself; when
  enabled, only read-write opens migrate, after a backup and with a resumable temp file. Read-only
  opens never write (consistent with the existing v1 migration and read-only rules). A later
  release can enable auto-upgrade by default after a migration soak.

### 4.5 Revocation and the "algorithm broken tomorrow" runbook

1. Ship a release whose registry contains suite B and whose policy can write B while still
   reading A; docs/telemetry announce the migration window.
2. Operators/users open with the new version; call `UpgradeCryptoSuiteAsync(B)` or set
   `AutoUpgradeOnOpen`; backups are taken and verified; the old suite is removed from the file.
3. Mark A revoked in policy. Normal opens of A files fail with `RevokedCryptoSuiteException`
   (path, suite, migration command) — not a generic exception and never a silent downgrade.
4. Only an explicit `AllowRevokedForMigration` admin policy can open A solely to migrate it to
   B; once migrated, the file no longer needs A.
5. Old clients cannot open v3 files; they fail with a clear format-version error. The
   pre-migration `.backup` is the documented downgrade path.
6. Unknown, unsupported and revoked suites raise distinct typed exceptions; `CryptoInfo` and
   `DatabaseProbe` answer what a file needs without opening its data.

### 4.6 Hybrid key wrapping and signatures — concrete scope

- **Hybrid recipient wrap (`HybridMlKem768EcdhP256WrapV1`)**:
  - Recipient key pair: ML-KEM-768 (`MLKem`) + ECDH P-256 (`ECDiffieHellman`), exported in a
    versioned recipient key envelope; private key never enters a database bootstrap.
  - Wrap: encapsulate to ML-KEM public key → shared secret 1; ephemeral ECDH P-256 with recipient
    public key → shared secret 2; combine with HKDF-SHA256 using `info = "scdb-hybrid-wrap-v1"`
    and the scheme IDs; use derived 32-byte KEK with AES-256-GCM to wrap the DEK. Store both
    ciphertexts (ML-KEM ciphertext ~1,088 B, ephemeral ECDH public point, nonce/tag) in a
    TLV wrap entry in the bootstrap.
  - Unwrap requires both decapsulation/ECDH outputs and verifies the AEAD; a corrupted or
    substituted ML-KEM ciphertext or ECDH point fails closed. Use capability checks
    (`MLKem.IsSupported`, algorithm support) and fail with a factual capability error, or select
    a classic wrap if policy explicitly allows it.
- **Hybrid signatures (`CompositeMlDsa65EcdsaP256V1`)**:
  - Prefer .NET 11 `CompositeMLDsa` where supported; otherwise a dual-signature envelope
    containing an ML-DSA-65 signature and an ECDSA P-256 signature over the same domain-separated
    payload, verified with both; algorithms and public keys identified by numeric suite IDs.
  - First consumers: backup manifests (extend `BackupDescriptor`/`ContentSha256` with a signed
    envelope so restores verify both hash and signature), migration journals, optional vector
    artifact authenticity; server-issued statements where a standard format exists.
  - Key management is explicit: server configuration supplies signing key references together
    with trust anchors; absent keys mean unsigned (legacy behavior), never silently trusted.
- **Server credentials and JWT:**
  - Replace configured-user `SHA-256(password)` with a versioned hash record
    (`pbkdf2-sha256$iterations$salt$hash` or approved KDF), accept legacy hex hashes for one
    release window and transparently upgrade on successful login; document rotation.
  - JWT: support a signing-key ring with `kid` and overlap window; keep standard JWT algorithms
    (HMAC now, asymmetric later); document that hybrid signatures live in manifest envelopes,
    not non-standard JWT `alg` values.
  - TLS: make `MinimumTlsVersion` default to `Tls13` where available, keep mTLS mapping, rely on
    OS TLS providers for PQC-hybrid key exchange, and surface negotiated protocol/cipher in
    server diagnostics.
- **Hash agility:** move manifest/artifact fingerprints behind `IHashSuite` (SHA-256 legacy ID 1,
  SHA-512/SHA-3 candidates), with dual-hash fields during migration. AEAD AAD always binds the
  hash suite IDs that appear in a signed/versioned envelope.

## 5. The swap test

The swap test is a first-class acceptance gate, not an afterthought. It must prove that changing
the algorithm is a configuration/migration operation rather than a storage-code change. Add it
under `tests/SharpCoreDB.Tests/Security/` and wire it into the existing xUnit v3 / MTP runner;
the AOT smoke should exercise the same path with a real second suite.

### 5.1 Test suites and fixtures

- `CryptoAgilitySwapTests.cs` — end-to-end single-file and directory scenarios.
- `CryptoAgilityGoldenV2313Tests.cs` — immutable golden fixtures produced by v2.3.13:
  password-mode `.scdb`, raw-key `.scdb`, directory database with `.salt`, an encrypted WAL,
  user store, index/vector artifact. They must open and round-trip with every future build until
  the documented legacy-read sunset.
- `CryptoPolicyFailClosedTests.cs` — unknown/unsupported/revoked suites, downgrade/tamper.
- `CryptoMigrationCrashTests.cs` — injected failures at every rewrite checkpoint.
- `HybridCryptoSuiteTests.cs` — ML-KEM + ECDH wrap, CompositeMLDsa/dual signatures, capability
  probes, platform-skip behavior.
- Test-only suites (registered only inside the test assembly via an internal test hook) are
  allowed to simulate a future AEAD and a deliberately broken suite; the production registry
  must never expose them. Use `ChaCha20Poly1305V1` as the real second production suite for the
  primary swap path; a deterministic test suite can additionally verify dispatch/format logic.

### 5.2 Required cases (all layouts where applicable)

| ID | Given / action | Expected |
|---|---|---|
| S1 | Create `.scdb` and directory DB under policy `read/write = Aes256GcmV1`; insert rows across INT/TEXT/BLOB/vector/overflow, create index/view/procedure/user, flush/WAL/reopen | `GetCryptoInfo().ActiveAead == Aes256GcmV1`; directory uses `.crypto` with a DEK wrap; data readable; no plaintext markers on disk |
| S2 | Reopen with policy `read = [Aes, ChaCha]`, `write = ChaCha`, `AutoUpgradeOnOpen = false`; read all rows | Reads succeed unchanged; file stays A (no implicit rewrite); `GetCryptoInfo()` reports A with B allowed |
| S3 | Call `UpgradeCryptoSuiteAsync(ChaCha20Poly1305V1)` with backup+verify | Result success; `ActiveAead == ChaCha`; reopen with policy read `[ChaCha]` only succeeds; row/table counts, schema, WAL and artifact integrity match; `.backup` exists and opens under A |
| S4 | Simulate an algorithm break: policy has `RevokedSuites = [Aes256GcmV1]` and `AllowedReadSuites = [ChaCha]`; open the old A file normally, then with `AllowRevokedForMigration = true` | Normal open fails with typed `RevokedCryptoSuiteException` naming path/suite/migration action; migration mode can open read-only-enough to migrate A→B, writes B, completes; normal A open still fails afterwards; migrated B file opens without migration mode |
| S5 | Crash/restart injection during S3 at each checkpoint: after temp header/bootstrap, after 25/50/75 % blocks, after temp flush, before rename, after rename | Original file remains openable under A after every pre-swap crash; temp files are cleaned or resumed; retry completes; no partial B file is ever treated as valid; `.backup` is preserved |
| S6 | Tamper with bootstrap/frame metadata: flip active suite ID, key ID, file ID, page ID, wrap suite ID, or swap two directory files / rename a file | Decryption fails with `CryptographicException` (authenticated AAD); no silent fallback; directory rename/swap fails authentication |
| S7 | Password change after swap: `ChangeEncryptionPasswordAsync` (single-file + directory) and `RotateEncryptionKeyAsync(newKey/newPassword)` | Password change is O(1): data-block bytes unchanged, wrap updated, key ID incremented, old password rejected, new password works under B; full rekey/suite change rewrites atomically and preserves data |
| S8 | Create with raw-key mode, then convert/password-wrap or rotate through a target suite | Raw-key format and envelope format interoperate per policy; raw key remains non-exported in bootstrap; reopen expected failures for wrong key |
| S9 | Hybrid recipient: create DB with password wrap + hybrid `ML-KEM-768 + ECDH P-256` wrap; open with password, open with recipient private key, corrupt either KEM component or ECDH share | Both legitimate paths return the same DEK/data; corrupted hybrid wrap fails closed; capability-unsupported platform produces explicit `UnsupportedCryptoSuiteException`, never a partial unwrap |
| S10 | Hybrid signatures: sign a backup manifest with `CompositeMLDsa` (or dual ML-DSA + ECDSA fallback), verify, tamper with manifest/signature/hash | Valid verifies; any tamper or wrong key/algorithm fails; unsigned legacy manifests retain documented legacy behavior and are never marked verified |
| S11 | Legacy golden fixtures from v2.3.13 (password, raw key, directory `.salt`, double-encrypted repair shape) | All read and round-trip with default policy; old password change/rotation behavior preserved; `DatabaseProbe.Identify` reports format version and (where available) suite IDs |
| S12 | Performance/allocation regression gate: 10k encrypt/decrypt calls through suite A via the registry vs direct AesGcm baseline, plus suite lookup cache warm path | No per-call allocation regression beyond ciphertext output; suite dispatch overhead within an agreed budget (suggest ≤2–5 % on the hot path; benchmark separately and report absolute numbers). Full suite/gate from `WORKLOG` conventions stays green |
| S13 | AOT/trim and PackageValidation | `SharpCoreDB.AotSmoke` publishes/runs with the swap path and a non-AES suite when supported; `dotnet pack` with `EnablePackageValidation` passes against 2.3.12; no new public API removed |

### 5.3 Test harness shape (illustrative)

```csharp
[Fact]
public async Task Swap_A_to_B_ReadsLegacy_Migrates_CrashSafely_And_RevokesA()
{
    // A = Aes256GcmV1, B = ChaCha20Poly1305V1; both built-in, B available on all CI OSes.
    var path = TempFile(".scdb");
    var policyA = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1);
    using (var db = factory.CreateWithOptions(path, "pw", Options(policyA)))
    {
        SeedAllShapes(db); // rows, overflow, WAL, user, index, vector artifact
        db.Flush();
    }

    // Read old data with B write-policy, but AutoUpgradeOnOpen=false -> no rewrite.
    var policyAB = CryptoPolicy.ForRead(A, B).WithWrite(B);
    using (var db = factory.CreateWithOptions(path, "pw", Options(policyAB)))
    {
        Assert.Equal(A, db.GetCryptoInfo().ActiveAead);
        AssertAllShapes(db);
    }

    // Explicit, crash-safe migration to B with backup + verify.
    using (var db = factory.CreateWithOptions(path, "pw", Options(policyAB)))
    {
        var result = await db.UpgradeCryptoSuiteAsync(AeadSuiteId.ChaCha20Poly1305V1,
            new CryptoMigrationOptions { Backup = true, Verify = true });
        Assert.True(result.Success);
        Assert.Equal(B, db.GetCryptoInfo().ActiveAead);
    }

    // Revoke A (simulated break): B-only policy opens; A-only policy fails closed.
    using (var db = factory.CreateWithOptions(path, "pw", Options(CryptoPolicy.For(B))))
    {
        AssertAllShapes(db);
    }
    var revoked = CryptoPolicy.For(B).WithRevoked(A);
    var ex = Assert.Throws<RevokedCryptoSuiteException>(
        () => factory.CreateWithOptions(path, "pw", Options(revoked)));
    Assert.Contains("UpgradeCryptoSuiteAsync", ex.Message);

    // Legacy golden fixture still reads under default policy; it is not silently upgraded.
    AssertAllShapes(factory.CreateWithOptions(GoldenV2313Path, "pw", DefaultOptionsForGolden()));
}
```

The real test will also parameterize `[Theory]` over `StorageMode.SingleFile`/`Directory`,
password/raw-key/hybrid setups, and add a deterministic failure-injection hook to
`CryptoMigrationOptions` (e.g. `Action<MigrationCheckpoint>? OnCheckpoint`) so S5 can kill at
named points without process-level hacks. Crash tests run in-process at every checkpoint and
assert the on-disk state is either the old complete database or a resumable temp, never a mixed
file.

## 6. Implementation phases and PR breakdown

Each phase keeps the full suite/gate green, adds tests for its slice and updates `docs/CHANGELOG.md`,
`WORKLOG.md` and the relevant docs. No phase removes a legacy reader.

| Phase / PR | Content | Exit criteria |
|---|---|---|
| **P1 — `refactor(crypto): suite abstraction (no wire change)`** | Add `SharpCoreDB.Services.Cryptography` registry/role interfaces + `Aes256GcmV1Suite`/`Pbkdf2Sha256V1` adapters; route `AesGcmEncryption`, `CryptoService`, `PageEncryption`, `DatabaseFile`, `Storage` record/whole-file paths, `SingleFileStorageProvider`, `BufferedAesEncryption`/`InsertOptimizations` through it; keep every byte of v2 wire format identical; add golden v2.3.13 fixtures and allocation/perf baseline | Existing tests + golden fixtures green on all OS; `dotnet pack` ApiCompat clean; no public signature removed; hot-path allocation parity |
| **P2 — `feat(crypto): CryptoBootstrap and envelope keys (v3 opt-in)`** | Add `CryptoBootstrap` TLV, `FormatVersion = 3` opt-in for new files, `DatabaseProbe`/`CryptoInfo`, directory `.crypto` bootstrap + per-file HKDF keys, `.salt` legacy adapter; `CryptoPolicy` in `DatabaseOptions`; no default change | New v3 files open/read/write both layouts; legacy fixtures unchanged; probe reports suite/capabilities; crash/rename tests |
| **P3 — `feat(crypto): suite swap, migration API and revocation`** | `ChaCha20Poly1305V1` suite, `UpgradeCryptoSuiteAsync`, crash-safe temp rewrite for both layouts with backup/verify/checkpoint hook, `RevokedCryptoSuiteException`, `AllowRevokedForMigration`, S1–S8, S11–S13 swap tests, first runbook docs; optional v3 per-frame suite ID for mixed reads | Swap test passes on ubuntu/windows/macos; migration crash matrix green; revocation fails closed and migration path works; performance budget met |
| **P4 — `feat(crypto): hybrid wraps and signatures`** | `HybridMlKem768EcdhP256WrapV1` using .NET 11 `MLKem` + ECDH P-256 + HKDF; `CompositeMLDsa`/dual-signature manifest envelopes; backup manifest signing/verification; server tenant provider recipient key reference; capability probes + fallback policy; S9–S10 | Hybrid wrap/sign round-trips on supported OSes; platform-unsupported fails explicitly; AOT smoke; no new third-party crypto dependency |
| **P5 — `feat(crypto): server credentials, KDF and rollout`** | Versioned PHC-style user hashes (configured users + DB user store), KDF suite migration (`Pbkdf2Sha512V1`, HKDF subkeys, optional approved Argon2id evaluation), JWT key ring/`kid`, TLS 1.3 policy, hash agility for manifests/artifacts, docs/upgrade guide, telemetry/diagnostics, deprecation schedule; decide default suite/auto-upgrade timing | Security review + Sonar gate ok; legacy acceptance/re-hash tested; docs complete; release notes/migration guide; owner decision on default switch |

### 6.1 Suggested sequencing relative to the release line

- P1–P3 can ship as minor/patch releases without changing the default format: only files created
  with an explicit v3/other-suite policy change shape; default users see no difference.
- P4 can ship feature-gated behind policy; hybrid support is additive and platform-probed.
- P5's default-write change and eventual legacy-sunset require a major-version decision and an
  explicit owner sign-off; the migration path and swap test must have been green for a full
  release before any default flips or legacy read removal.

## 7. Acceptance criteria

The agility work is done only when all of these hold:

- **Swap is configuration + one API call:** a new AEAD/KDF/wrap/signature implementation is added
  to the registry and policy with no edits to storage, WAL, page, SQL or provider internals.
- **No hard-coded algorithm assumptions remain on the hot path:** `AesGcmEncryption`-specific
  overlap checks, 28-byte overhead constants, WAL payload caps and page sizing derive from the
  suite (`IAeadSuite`) rather than from AES-GCM constants; `grep` for `AesGcm` in storage/format
  code should find only the legacy adapter/tests.
- **Legacy is forever-readable within the support window:** golden v2.3.13 fixtures (and v1
  format) open and round-trip on every platform; old passwords/keys keep working; old clients
  reject v3 files with a clear error and never touch data.
- **Fail closed:** unknown, unsupported, revoked, tampered and downgraded suite metadata raises a
  typed, actionable error; no fallback, no silent rewrite on read-only opens.
- **Crash-safe migration:** single-file and directory migration survive killed processes at every
  checkpoint, keep the original valid until swap, verify the target by reopening before swap,
  and preserve a backup; directory locks/retries and existing swap semantics are honored.
- **The swap test is an automated gate:** S1–S13 in `tests/SharpCoreDB.Tests/Security` pass on
  ubuntu/windows/macos through the CI filter; the AOT smoke covers the swap path; PackageValidation
  passes; the full suite/gate stay green (same discipline as the performance campaign WORKLOG).
- **Hybrid is real, not marketing:** ML-KEM + ECDH wrap and hybrid signature verification have
  positive and negative tests, platform capability probes and explicit capability errors; no
  custom primitive or non-standard JWT algorithm is introduced.
- **User impact is documented:** `docs/scdb/ENCRYPTION.md`, `docs/DATABASE_FILES.md`, NuGet
  READMEs and a migration/upgrade guide explain what changed, how automatic/explicit migration
  works, how to verify (`DatabaseProbe`/`GetCryptoInfo`), and how to roll back from the backup.
  `CHANGELOG`/`WORKLOG` record the measured results and the policy/default decisions.

## 8. Risks, open questions and owner decisions

| Item | Risk / question | Mitigation / recommendation |
|---|---|---|
| Format v3 compatibility | Old clients cannot open v3; users may downgrade package accidentally | Version the format explicitly, fail with a clear upgrade message, take backup before migration, document downgrade via `.backup`; keep v3 opt-in until the release line is ready |
| Bootstrap layout | Variable-sized ML-KEM ciphertext/signatures do not fit the 512-byte header | Put `CryptoBootstrap` in a variable-length record immediately after the header, referenced from reserved header bytes; write a small format ADR + round-trip/fuzz tests before P3 |
| Platform ML-KEM/ML-DSA support | CNG/OpenSSL provider support differs by OS/version; CI may lack a provider | Runtime `IsSupported`/`IsAlgorithmSupported` probes; hybrid suites feature-gated; tests skip only on explicit capability with a tracked reason; symmetric default remains universally supported |
| Password strength | Hybrid wrap does not protect a weak password; offline KDF attacks remain | Keep 600k+ PBKDF2 and evaluate Argon2id under dependency policy; document strong-password requirement; hybrid is for recipients/KMS, not a password substitute |
| Migration cost | Full rewrite of a multi-GB file/directory pauses writers and needs temp space | Offline atomic path first (matches existing rekey/vacuum); then mixed-suite per-frame online rewriter with checkpoint/resume; test crash matrix; expose progress/cancellation |
| Directory layout | `.salt`→`.crypto` changes multi-file behavior; per-file HKDF + path AAD must be consistent across all storage paths | Centralize file-context binding; golden directory fixtures; test rename/swap tamper; use existing directory swap/retry helper |
| Performance | Suite dispatch could regress the hot path that the campaign just optimized | Cache suite per key/file and per-thread cipher; sealed wrappers; compare against direct AesGcm baseline; gate allocation parity and report absolute numbers in WORKLOG |
| Public API stability | `ICryptoService`/`AesGcmEncryption` are public; changing signatures breaks consumers | Keep adapters and add new types/members; run PackageValidation gate; baseline bump each release; no removals before a major version |
| KDF dependency policy | Argon2id/memory-hard KDF is not built into .NET | Keep PBKDF2-SHA512/HKDF in-box; evaluate a vetted dependency only with owner approval and dependency audit; never silently change default |
| Default switch / auto-upgrade | Changing default writes or auto-migrating can surprise users/backups | Default stays legacy through the agility releases; `AutoUpgradeOnOpen` opt-in; require owner sign-off and a full release of green swap/migration tests before flipping |
| Keys/trust anchors for hybrid signatures | Signing keys must be managed/rotated; absence of keys could be mistaken for valid | Explicit key references + trust anchors in server config; unsigned = legacy unverified; verify both components; key rotation overlap; document key custody |

Open questions for the owner before P2/P5:

1. Which target .NET/OS baseline must hybrid ML-KEM/ML-DSA support (all three CI OSes, or
   feature-gated on supported providers)?
2. Is a new NuGet dependency (e.g. a vetted Argon2id implementation) acceptable, or should KDF
   agility stay strictly in-box (`PBKDF2`/`HKDF`)?
3. Should v3 become the default write format in the next major release, and is automatic
   migration (`AutoUpgradeOnOpen`) acceptable once the swap test has soaked for one release?
4. Who owns recipient/signing key custody and trust anchors for hybrid wraps/signed backups
   (server config, external KMS, or both)?

## 9. Code touchpoints (for the implementation PRs)

- **Formats/headers:** `src/SharpCoreDB/Storage/Scdb/ScdbStructures.cs`,
  `src/SharpCoreDB/Storage/SingleFileStorageProvider.cs`,
  `src/SharpCoreDB/Storage/DatabaseProbe.cs`, `docs/DATABASE_FILES.md`,
  `docs/scdb/ENCRYPTION.md`.
- **Crypto core:** `src/SharpCoreDB/Services/AesGcmEncryption.cs`,
  `src/SharpCoreDB/Services/CryptoService.cs`, `src/SharpCoreDB/Interfaces/ICryptoService.cs`,
  `src/SharpCoreDB/Constants/CryptoConstants.cs`, new
  `src/SharpCoreDB/Services/Cryptography/*`.
- **Page/record/WAL paths:** `src/SharpCoreDB/Core/File/DatabaseFile.cs`,
  `src/SharpCoreDB/Core/File/PageEncryption.cs`, `src/SharpCoreDB/Services/Storage.*.cs`,
  `src/SharpCoreDB/Storage/WalManager.cs`,
  `src/SharpCoreDB/Optimizations/BufferedAesEncryption.cs`,
  `src/SharpCoreDB/Optimizations/InsertOptimizations.cs`.
- **Rotation/migration/backups:** `src/SharpCoreDB/Database/Core/Database.Vacuum.cs`,
  `src/SharpCoreDB/Database/DatabaseFactory.Password.cs`,
  `src/SharpCoreDB/Database/DatabaseFactory.Backup.cs`,
  `src/SharpCoreDB/Storage/VectorIndexArtifact.cs`.
- **Server/auth:** `src/SharpCoreDB.Server.Core/Security/TenantEncryptionKeyProvider.cs`,
  `src/SharpCoreDB.Server.Core/Tenancy/TenantEncryptionKeyRotationService.cs`,
  `src/SharpCoreDB.Server.Core/Security/UserAuthenticationService.cs`,
  `src/SharpCoreDB.Server.Core/Security/JwtTokenService.cs`,
  `src/SharpCoreDB.Server.Core/Configuration/ServerConfiguration.cs`,
  `src/SharpCoreDB.Server.Core/Tenancy/DatabaseBackupService.cs`.
- **Tests/tooling:** `tests/SharpCoreDB.Tests/Security/` (new swap/golden/hybrid tests),
  existing `*Encryption*Tests.cs`, `tests/SharpCoreDB.Tests/Documentation/DocumentationConsistencyTests.cs`,
  `tools/SharpCoreDB.AotSmoke`, `SharpCoreDB.CI.slnf`, CI workflows.

## 10. Recommended first step

Start with **P1 (no wire change)** as a small, low-risk PR: introduce the closed suite registry
and adapters, route every current AES-GCM/PBKDF2 call site through them while keeping v2 files
byte-compatible, add the v2.3.13 golden fixtures and a baseline allocation/perf check. Only after
P1 is green on all three OSes should P2 (format v3 / bootstrap) be opened; this keeps the blast
radius of the format change separate from the refactor and gives the swap test its stable
foundation.

