# Storage & Engine Guide

> How SharpCoreDB stores, encrypts, and persists data — modes, engines, single-file format,
> and metadata. Deep dives below.

---

## Storage modes

| Mode | When to use | Docs |
|------|-------------|------|
| **Directory mode** (default) | OLTP with many tables; per-record encryption; debuggability | this page |
| **Single-file `.scdb`** | Portable / app-store scenarios; one encrypted file | [SINGLE_FILE_SQL_LIMITATIONS.md](SINGLE_FILE_SQL_LIMITATIONS.md) |
| **Columnar storage** | Analytics / SIMD aggregates | [`../analytics/README.md`](../analytics/README.md) |

## Engine modes

| Engine | Best for | Docs |
|--------|----------|------|
| Append-only | Bulk ingestion, append-heavy writes | [STORAGE_MODE_GUIDANCE.md](STORAGE_MODE_GUIDANCE.md) |
| Page-based | OLTP with many in-place updates | [STORAGE_MODE_GUIDANCE.md](STORAGE_MODE_GUIDANCE.md) |

## Topics

- **Storage modes (directory vs single-file)** and **engine modes** (append-only vs page-based) are covered above.
- **Single-file SQL support & limitations**:
  [SINGLE_FILE_SQL_LIMITATIONS.md](SINGLE_FILE_SQL_LIMITATIONS.md)
- **Concurrent write transactions — the requirement and its reproducible acceptance tests**:
  [CONCURRENT_WRITERS_REQUIREMENT.md](CONCURRENT_WRITERS_REQUIREMENT.md)
- **MVCC engine design — the chosen model (commit-LSN snapshots) and `MvccStore`, its disk-backed implementation**:
  [MVCC_ENGINE_DESIGN.md](MVCC_ENGINE_DESIGN.md)
- **Serialization & binary formats**:
  [`../serialization/README.md`](../serialization/README.md) ·
  [`../serialization/SERIALIZATION_AND_STORAGE_GUIDE.md`](../serialization/SERIALIZATION_AND_STORAGE_GUIDE.md)

## Manual

See the [Database Core](../manual/database.md) chapter of the v2.0 manual for API-level guidance,
transactions & WAL, and AES-256-GCM encryption.
