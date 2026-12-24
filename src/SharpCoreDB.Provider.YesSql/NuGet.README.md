# SharpCoreDB.Provider.YesSql 2.3.17

> Current package version **2.3.17**; the release notes below describe the version they name.
**YesSql Provider for SharpCoreDB**

YesSql ORM integration with SharpCoreDB's encryption and performance for document-oriented patterns.

## Patch updates in v2.3.17

-  **Aligned package metadata and version references to the synchronized 2.3.17 release line.**
-  Inherits the core 2.3.17 engine changes: schema-qualified names, sequences and identity/computed-column metadata, the PostgreSQL-wire catalog parity fixes, and the single-file storage durability fixes (#899, #903-#906).
-  No public API removed and no breaking change from 2.3.16.

## Features

-  Inherits metadata improvements from SharpCoreDB v2.3.17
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
dotnet add package SharpCoreDB.Provider.YesSql --version 2.3.17
```

**Requires:** SharpCoreDB v2.3.17+, YesSql.Core v5.4.7+

---

**Version:** 2.3.17 | **Status:**  Production Ready

