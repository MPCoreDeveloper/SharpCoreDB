// <copyright file="DistributedTransactionTwoPhaseCommitTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Distributed.Sharding;
using SharpCoreDB.Distributed.Transactions;
using Xunit;

/// <summary>
/// Regression tests for issue #1186: PrepareTransactionAsync must complete the prepare phase and reach Prepared
/// before CommitTransactionAsync is called.
/// </summary>
public sealed class DistributedTransactionTwoPhaseCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb-2pc-{Guid.NewGuid():N}");

    [Fact]
    public async Task PrepareThenCommit_TransitionsTransactionToPreparedAndCommitted()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);

        var shardManager = new ShardManager();
        foreach (var id in new[] { "s0", "s1" })
        {
            var path = Path.Combine(_root, id + ".scdb");
            await using (var db = factory.Create(path, "pw"))
            {
                db.ExecuteSQL("CREATE TABLE T (Id INT PRIMARY KEY, V TEXT)");
                db.Flush();
            }

            shardManager.RegisterShard(id, $"Data Source={path};Password=pw;ReadOnly=false", isMaster: true);
        }

        await using var manager = new DistributedTransactionManager(shardManager);
        var txId = Guid.NewGuid().ToString("N");
        await manager.StartAsync();
        await manager.BeginTransactionAsync(txId, new[] { "s0", "s1" });

        await manager.PrepareTransactionAsync(txId);
        Assert.Equal(TransactionStatus.Prepared, manager.GetTransactionStatus(txId));

        await manager.CommitTransactionAsync(txId);
        Assert.Equal(TransactionStatus.Committed, manager.GetTransactionStatus(txId));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
