<div align="center">
  <img src="https://raw.githubusercontent.com/MPCoreDeveloper/SharpCoreDB/master/SharpCoreDB.jpg" alt="SharpCoreDB Logo" width="200"/>

  # SharpCoreDB.Serilog.Sinks

  **High-Performance Serilog Sink for SharpCoreDB**

  **Version: 1.9.1 (Phase 9.2)
  **Status:** Production Ready

  [![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
  [![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/download)
  [![NuGet](https://img.shields.io/badge/NuGet-2.3.20-blue.svg)](https://www.nuget.org/packages/SharpCoreDB.Serilog.Sinks)
  [![Serilog](https://img.shields.io/badge/Serilog-4.x-purple.svg)](https://serilog.net/)

</div>

---

Serilog sink package for `SharpCoreDB`.

**Version:** `v2.3.20`
**Package:** `SharpCoreDB.Serilog.Sinks`

## Patch updates in v2.3.20

-  **Aligned package metadata and version references to the synchronized 2.3.20 release line.**
-  Inherits the core 2.3.20 engine changes: `ConcurrencyMode` as an ADO.NET connection-string option (a single-writer and a multi-writer handle of one path never share a pool instance), a multi-writer database's layout marker (a single-writer open of one is refused with the mode named), and the single-file flush race fix (#921).
-  No public API removed and no breaking change from 2.3.16.

## Features

- Batch-oriented sink design for efficient write throughput
- Supports async logging pipelines
- Can benefit from SharpCoreDB encryption at rest
- Integrates with standard Serilog configuration flows

## Changes in v2.3.20

- Package/docs aligned to `v2.3.20`
- Documentation cleaned up for production sink usage
- Inherits SharpCoreDB core metadata/parser reliability fixes
- No intended breaking changes from v1.5.0

## Installation

```bash
dotnet add package SharpCoreDB.Serilog.Sinks --version 2.3.20
```

## Documentation

- `docs/INDEX.md`
- Root README: `README.md`

