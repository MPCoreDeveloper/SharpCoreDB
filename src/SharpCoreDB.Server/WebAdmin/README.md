# WebAdmin — moved to SCDMS

**The web admin portal is no longer part of this repository.**

The Razor Pages admin UI that used to live in this folder (`src/SharpCoreDB.Server/WebAdmin/Pages` —
dashboard, databases, query, metrics, login/logout) has been removed from `SharpCoreDB.Server`.
The graphical management UI is maintained in its own repository:

## 🔗 [github.com/MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)

**SCDMS** (Sharp Core Database Management System, by analogy to SSMS) is the management environment for
SharpCoreDB — browser/database tooling, query runner, schema inspector, metrics and backups. It ships its own
release cadence against the `SharpCoreDB` NuGet packages and talks to the server over gRPC, the REST API and
the PostgreSQL wire protocol.

## What that means for this repository

- `SharpCoreDB.Server` is an **API-only** host: gRPC, the HTTPS REST API, the PostgreSQL wire protocol and the
  binary protocol. There is no `/admin` route, no Razor Pages, no admin cookie scheme.
- The former `EnableWebAdmin` / `WebAdminPath` server configuration keys are gone — remove them from your
  `appsettings.json` (unknown keys are ignored, but they no longer do anything).
- For administration use **SCDMS**, the REST API (`/api/v1/...`) or the gRPC surface (`DatabaseService`).

See [`docs/SCDMS.md`](../../../docs/SCDMS.md) for the contract SCDMS consumes (gRPC surface, capability ids,
versioning) and [`docs/server/ADMIN_TOOLING_GUIDE.md`](../../../docs/server/ADMIN_TOOLING_GUIDE.md) for the
remaining admin surface (REST, metrics, health, backups).
