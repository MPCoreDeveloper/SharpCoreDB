# SharpCoreDB.Provider.YesSql 2.3.16

> Current package version **2.3.16**; the release notes below describe the version they name.
**YesSql Provider for SharpCoreDB**

YesSql ORM integration with SharpCoreDB's encryption and performance for document-oriented patterns.

## Patch updates in v2.3.16

-  **Parameterized query binding fixed** (Issue #336): named-parameter binding is token-aware, so parameter names that are prefixes of others (e.g. `@t` vs `@tid`) no longer corrupt the SQL.
-  **Server parameter pass-through fixed** (Issue #337): `request.Parameters` are forwarded on gRPC, the binary (PostgreSQL) protocol and WebSocket.
-  **ULID encoding is now standards-compliant**: ULIDs follow the official Crockford Base32 spec and are interchangeable with Python/Java/Go implementations.
-  **NuGet dependencies updated** to their latest stable versions.
-  Aligned package metadata and version references to the synchronized 2.3.16 release line.
-  Release automation now publishes all packable SharpCoreDB packages in CI/CD.

## Features

-  Inherits metadata improvements from SharpCoreDB v2.3.16
-  YesSql provider integration
-  Enterprise features support
-  Zero breaking changes

##  Key Features

- **YesSql Integration**: Document-oriented ORM patterns
- **OrchardCore Compatible**: Works with OrchardCore CMS
- **Encryption**: Transparent AES-256-GCM encryption
- **Performance**: High-speed document queries
- **Indexing**: Custom document indexing strategies

##  Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.16
```

**Requires:** SharpCoreDB v2.3.16+, YesSql.Core v5.4.7+

---

**Version:** 2.3.16 | **Status:**  Production Ready

