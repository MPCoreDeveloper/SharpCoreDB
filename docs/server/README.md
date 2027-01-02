# SharpCoreDB Server Documentation

SharpCoreDB Server turns SharpCoreDB into a **real network database server** for .NET 11.

**Version line:** `v2.3.24` (`master`, net11.0 / C# 15)

## Highlights

- gRPC-first server runtime over HTTPS (HTTP/2 + HTTP/3)
- Multi-database hosting with system-database security model
- JWT/RBAC baseline with optional mTLS hardening
- Production operations guidance for health, metrics, and deployment
- Optional change notifications and TLS cross-node fan-out (2.3.24)

## What Server Mode Means

In server mode, SharpCoreDB runs as a network service instead of an in-process embedded engine:

- **Primary protocol:** gRPC over HTTPS (HTTP/2 + HTTP/3)
- **Secondary protocols:** HTTPS REST API and WebSocket streaming
- **Security model:** TLS 1.2+, JWT, optional mTLS, RBAC
- **Operational model:** multi-database hosting, health checks, metrics, connection pooling

## Start Here

- `../FEATURE_MATRIX.md` — package feature coverage
- `QUICKSTART.md` — first server startup in minutes
- `INSTALLATION.md` — platform-specific installation and service setup
- `CONFIGURATION_SCHEMA.md` — full server configuration reference

## Installers and Deployment

- **Windows Service:** `installers/windows/install-service.ps1`
- **Linux systemd:** `installers/linux/install.sh`
- **macOS launchd:** `installers/macos/install.sh`
- **Docker:** `src/SharpCoreDB.Server/docker-compose.yml`
- **.NET Aspire:** `ASPIRE_INTEGRATION.md` — `SharpCoreDB.Aspire.Hosting` package + server container image

For complete production installation instructions, see `INSTALLATION.md`.

## API and Protocols

- `REST_API.md`
- `BINARY_PROTOCOL_SPEC.md`
- `CLIENT_GUIDE.md`

## Security and Operations

- `SECURITY.md`
- `SYSTEM_DATABASES_SECURITY.md`
- `DURABILITY.md` — the crash contract per durability mode and the kill -9 suite that pins it

## Eventing and Stream Model

- `EVENT_STREAM_MODEL_FINAL.md`
- `CHANGE_NOTIFICATIONS.md` — optional change notification service (gRPC/WebSocket/PostgreSQL-wire `scdb_changes_<table>`, resume tokens, backpressure)
- `CROSS_NODE_FAN_OUT.md` — optional TLS peer-to-peer change notification fan-out

## Maintenance Note

Superseded phase plans, kickoff notes, RFC documents, and completion status reports have been removed to keep server documentation focused on current operational guidance. Event sourcing is now available via the `SharpCoreDB.EventSourcing` package.


