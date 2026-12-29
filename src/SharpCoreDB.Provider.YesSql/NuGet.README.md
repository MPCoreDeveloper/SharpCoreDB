# SharpCoreDB.Provider.YesSql 2.3.22

> Current package version **2.3.22**; the release notes below describe the version they name.
**YesSql Provider for SharpCoreDB**

YesSql ORM integration with SharpCoreDB's encryption and performance for document-oriented patterns.

## Patch updates in v2.3.22

-  **Aligned package metadata and version references to the synchronized 2.3.22 release line.**
-  Inherits the core 2.3.22 changes: PostgreSQL-wire TLS/password authentication, SCRAM-SHA-256, RBAC and database grants, RLS-safe catalog routing, SQL/JSON functions and indexes, EF Core 11 provider parity, DiskANN and vector-index improvements, covering and filtered indexes, broader T-SQL parity and the single-file rollback/registry-race fixes (#970).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits the engine changes of SharpCoreDB v2.3.22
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
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.22
```

**Requires:** SharpCoreDB v2.3.22+, YesSql.Core v5.4.7+

---

**Version:** 2.3.22 | **Status:**  Production Ready

