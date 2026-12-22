# SharpCoreDB.Client

.NET client library for `SharpCoreDB.Server`.

**Version:** `v2.3.16`
**Package:** `SharpCoreDB.Client`

## Patch updates in v2.3.16

-  **Parameterized query binding fixed** (Issue #336): named-parameter binding is token-aware, so parameter names that are prefixes of others (e.g. `@t` vs `@tid`) no longer corrupt the SQL.
-  **Server parameter pass-through fixed** (Issue #337): `request.Parameters` are forwarded on gRPC, the binary (PostgreSQL) protocol and WebSocket.
-  **ULID encoding is now standards-compliant**: ULIDs follow the official Crockford Base32 spec and are interchangeable with Python/Java/Go implementations.
-  **NuGet dependencies updated** to their latest stable versions.
-  Aligned package metadata and version references to the synchronized 2.3.16 release line.
-  Release automation now publishes all packable SharpCoreDB packages in CI/CD.
- Async connection, command, and data-reader workflows
- Parameterized command execution
- gRPC-first client model for SharpCoreDB server deployments

## Changes in v2.3.16

- Package/docs synchronized to `v2.3.16`
- Documentation aligned to current client API surface
- Works with server-side v2.3.16 security and protocol stack

## Installation

```bash
dotnet add package SharpCoreDB.Client --version 2.3.16
```

## Documentation

- `docs/INDEX.md`
- `src/SharpCoreDB.Client/NuGet.README.md`

