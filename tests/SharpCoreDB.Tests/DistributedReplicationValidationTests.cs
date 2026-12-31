// <copyright file="DistributedReplicationValidationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Distributed.Replication;
using SharpCoreDB.Distributed.Sharding;
using Xunit;

/// <summary>
/// Regression tests for issue #1191: invalid replication operations must fail instead of silently succeeding.
/// </summary>
public sealed class DistributedReplicationValidationTests
{
    [Fact]
    public async Task AddReplicaAsync_WhenNodeIsItsOwnReplica_ThrowsArgumentException()
    {
        var shards = new ShardManager();
        shards.RegisterShard("m", "Data Source=m.scdb;Password=p", isMaster: true);
        await using var manager = new ReplicationManager(shards);

        await Assert.ThrowsAsync<ArgumentException>(() => manager.AddReplicaAsync("m", "m"));
    }

    [Fact]
    public async Task PromoteReplicaAsync_WhenReplicaDoesNotExist_ThrowsInvalidOperationException()
    {
        await using var manager = new ReplicationManager(new ShardManager());

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PromoteReplicaAsync("ghost"));
    }
}
