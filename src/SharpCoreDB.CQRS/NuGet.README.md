# SharpCoreDB.CQRS 2.3.21

> Current package version **2.3.21**; the release notes below describe the version they name.
CQRS and outbox primitives for `SharpCoreDB`.

## Patch updates in v2.3.21

-  **Aligned package metadata and version references to the synchronized 2.3.21 release line.**
-  Inherits the core 2.3.21 engine changes: crash-atomic transactions on both layouts (#930), SQL Server's covering-index DDL (`CREATE [UNIQUE] [NON]CLUSTERED INDEX ... INCLUDE (...)`, #931) and `NULLS FIRST|LAST` / `COLLATE` in a grouped `ORDER BY`.
-  No public API removed and no breaking change from 2.3.16.

## Features

- Command contracts and handler abstractions
- In-memory and DI-backed command dispatching
- Aggregate root base with pending event collection
- In-memory/persistent outbox stores
- Retry/dead-letter-capable outbox dispatch worker support

## Changes in v2.3.21

- Package/docs synchronized to `v2.3.21`
- Outbox reliability guidance expanded (retry + dead-letter + worker flow)

## Installation

```bash
dotnet add package SharpCoreDB.CQRS --version 2.3.21
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.CQRS/README.md`

