# SharpCoreDB.Distributed

**Distributed Database Extension for SharpCoreDB**

[![NuGet](https://img.shields.io/badge/NuGet-2.3.23-blue.svg)](https://www.nuget.org/packages/SharpCoreDB.Distributed)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

## Patch updates in v2.3.23

-  **Aligned package metadata and version references to the synchronized 2.3.23 release line.**
-  Inherits the core 2.3.23 changes: the #1181?#1222 issue sweep (Graph edge-table traversal and GraphRAG validation/idempotent init, FullTextIndex duplicate ids, distributed 2PC and shard validation, backup snapshot re-keying/atomic copies, Serilog ownership, Functional SQL predicates, analytics overflow, tokenizer fixes, Error equality, password-hasher empty hash, file truncation validation, outbox payload-hash ids and shared retry validation, in-memory event-store validation, projection runtime names, directory single-writer enforcement, Provider.Sync metadata/PK mapping and killed-sync recovery, protocol deduplication, backup client integrity/kind parsing, NetworkServer gRPC-port guard, ADO.NET factory auto-registration, EF Core concurrency tokens and FluentMigrator SQLite generator) and the documentation audit.
-  No public API removed and no breaking change from 2.3.16.

SharpCoreDB.Distributed extends SharpCoreDB with enterprise-scale distributed capabilities:

- **Horizontal Sharding**: Distribute data across multiple nodes
- **Replication**: Master-slave replication for high availability
- **Backup Strategies**: Automated backup and point-in-time recovery
- **Distributed Queries**: Cross-shard query execution
- **Load Balancing**: Intelligent request routing

## Quick Start

```csharp
using SharpCoreDB.Distributed.Sharding;

// Create a shard through ShardOperations: it validates the connection string, registers the
// shard, tests connectivity and initializes the database before marking the shard Online.
var shardManager = new ShardManager();
var router = new ShardRouter(shardManager, new HashShardKey("UserId"));
var operations = new ShardOperations(shardManager, router);

await operations.CreateShardAsync("shard-1", "Path=shard1.scdb;Password=changeme", isMaster: true);
shardManager.RegisterShard("shard-2", "Path=shard2.scdb;Password=changeme");

var shardId = router.GetShardForValue(42);
```

## Features

### Sharding Strategies
- **Hash Sharding**: Even distribution using hash functions
- **Range Sharding**: Partition by value ranges
- **List Sharding**: Explicit shard assignment

### Replication
- **Master-Slave**: Automatic replication to read replicas
- **Failover**: Automatic promotion of healthy replicas
- **Consistency**: Configurable consistency levels

### Backup & Recovery
- **Incremental Backups**: Efficient backup of changes only
- **Point-in-Time Recovery**: Restore to any point in time
- **Validation**: Automatic backup integrity checking

### Distributed Queries
- **Cross-Shard Joins**: Join data across shard boundaries
- **Aggregation**: Distributed GROUP BY and aggregate functions
- **Transactions**: Two-phase commit across shards

## Architecture

```
┌─────────────────┐    ┌─────────────────┐
│   Shard 1       │    │   Shard 2       │
│ ┌─────────────┐ │    │ ┌─────────────┐ │
│ │ Master DB   │ │    │ │ Master DB   │ │
│ │ └───────────┘ │    │ │ └───────────┘ │
│ │ ┌───────────┐ │    │ │ ┌───────────┐ │
│ │ │ Replica   │ │    │ │ │ Replica   │ │
│ │ └───────────┘ │    │ │ └───────────┘ │
│ └─────────────┘ │    │ └─────────────┘ │
└─────────────────┘    └─────────────────┘
         │                       │
         └───────────────────────┘
              Load Balancer
```

## Performance

- **100+ Shards**: Scale horizontally across multiple nodes
- **Sub-second Queries**: Cross-shard query performance
- **Zero Downtime**: Automatic failover and recovery
- **Minimal Overhead**: <1% performance impact for local operations

## Use Cases

- **High-Volume Applications**: Handle millions of users/transactions
- **Global Services**: Distribute data across geographic regions
- **Analytics Platforms**: Parallel processing across shards
- **IoT Systems**: Scale to handle massive sensor data streams

## Documentation

- [Distributed Architecture Guide](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/distributed/README.md)
  (sharding, replication and transactions are covered there)

## Requirements

- SharpCoreDB.Core v1.3.5+
- .NET 11.0+
- Network connectivity between shard nodes

## License

MIT License - see [LICENSE](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/LICENSE) for details.

# SharpCoreDB.Distributed 2.3.23
**Enterprise Distributed Database Features**

Multi-master replication, distributed transactions, and automatic sharding - Phase 10 complete with sub-100ms replication latency.

##  What's New in v2.3.23

-  Phase 10.2: Multi-master replication with vector clocks
-  Phase 10.3: Distributed transactions with 2PC protocol
-  Automatic conflict resolution (Last-Write-Wins, Merge, Custom)
-  Horizontal sharding with automatic data distribution
-  <100ms replication latency, 50K writes/sec throughput

##  Key Features

- **Multi-Master Replication**: Concurrent writes across nodes with vector clocks
- **Distributed Transactions**: 2PC protocol for ACID across shards
- **Horizontal Sharding**: Automatic data distribution and routing
- **Conflict Resolution**: LWW, merge, or custom strategies
- **Failover**: <5 second automatic failover
- **Monitoring**: Real-time replication health metrics

##  Performance

- **Replication Latency**: <100ms across nodes
- **Throughput**: 50K writes/sec across 3 nodes
- **Conflict Resolution**: <100μs per conflict
- **Failover Time**: <5 seconds

##  Use Cases

- **Distributed Applications**: Multiple data centers, low-latency access
- **High Availability**: Survive node failures transparently
- **Geo-Distribution**: Serve users from closest region
- **Multi-Tenant**: Shard data by tenant for isolation

##  Documentation

- [Distributed Overview](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/distributed/README.md)
  (replication and transactions are covered there)
- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)

##  Installation

```bash
dotnet add package SharpCoreDB.Distributed --version 2.3.23
```

**Requires:** SharpCoreDB v2.3.23+

---

**Version:** 2.3.23 | **Status:**  Production Ready | **Phase:** 10 Complete

