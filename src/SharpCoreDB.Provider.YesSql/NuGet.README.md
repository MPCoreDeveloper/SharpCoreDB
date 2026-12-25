# SharpCoreDB.Provider.YesSql 2.3.18

> Current package version **2.3.18**; the release notes below describe the version they name.
**YesSql Provider for SharpCoreDB**

YesSql ORM integration with SharpCoreDB's encryption and performance for document-oriented patterns.

## Patch updates in v2.3.18

-  **Aligned package metadata and version references to the synchronized 2.3.18 release line.**
-  Inherits the core 2.3.18 engine changes: multi-writer databases (requirement R-CW: MVCC with commit-LSN snapshots, ConcurrencyMode.MultiWriter, row locks FOR UPDATE / SKIP LOCKED), the PostgreSQL-wire feature set (advisory locks including the shared forms and pg_advisory_unlock_all(), LISTEN/NOTIFY, CREATE POLICY row-level security) and the temporal, queue and EF Core fixes.
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.18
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
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.18
```

**Requires:** SharpCoreDB v2.3.18+, YesSql.Core v5.4.7+

---

**Version:** 2.3.18 | **Status:**  Production Ready

