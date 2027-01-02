# SharpCoreDB.Identity

Lightweight identity services for SharpCoreDB encrypted single-file databases.

## Patch updates in v2.3.24

-  **Aligned package metadata and version references to the synchronized 2.3.24 release line.**
-  Inherits the core 2.3.24 changes: the single-file FullSync and directory meta.dat durability fixes (#1287, #1289), chaos/differential SQLite fixes (#1274-#1280, #1285-#1286), single-file concurrent flush integrity and faster catalog reads, plus the optional new capabilities - automatic maintenance (#1272), secure change notifications (#1230), cross-node fan-out (#1244), the EventSourcing/Projections change-feed bridge (#1250), DELETE slot reuse (#1260) and SIMD VNNI/SVE2 kernels (#1255).
-  No public API removed and no breaking change from 2.3.16.

## Backwards Compatibility (Identity package)

SharpCoreDB.Identity 1.9.8 is **fully backwards compatible** with the 1.9.x line when used with the matching SharpCoreDB core package version.

- This 1.9.8 release was a version synchronization + documentation preparation release only. No public API, behavior, or data model changes were introduced in the Identity package.
- Public surface (SharpCoreDbIdentityService, SharpCoreUser/Role/Claim/Login entities, SharpCoreDbPasswordHasher, SharpCoreDbTokenProvider, SharpCoreIdentityOptions, SharpCoreSignInResult) remains stable and unchanged from 1.9.1.
- The package declares a conditional NuGet dependency on SharpCoreDB at the exact matching version (1.9.8). When consumed as a NuGet package, always pair with the same-version core (recommended for all optional packages such as Identity, EventSourcing, Projections, CQRS, etc.).
- All Identity tests pass (ConcurrencyTests, LockoutTests, PasswordHasherTests, PersistenceTests, SharpCoreDbIdentityServiceTests).
- No [Obsolete] or removal of previously public members in this release.
- Users on 1.9.1 can safely upgrade both core + Identity to 1.9.8 with no code 8changes required.

See `tests/SharpCoreDB.Identity.Tests/STABILITY_REPORT.md` and the service implementation for the full stable surface.

## Patch updates in v1.9.1 (historical)

-  Aligned package metadata and version references to the synchronized 1.9.1 release line.
-  Release automation now publishes all packable SharpCoreDB packages in CI/CD.

