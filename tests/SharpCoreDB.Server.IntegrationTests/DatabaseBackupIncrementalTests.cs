// <copyright file="DatabaseBackupIncrementalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Linq;
using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #612: incremental backups, their chain, and the retention invariant that makes a kept delta restorable. An
/// incremental measures against the <em>previous</em> backup of any kind, so reconstructing it means walking
/// <c>BaseId</c> back to a full and applying each step in order; retention must therefore keep a retained delta's base
/// even when that base falls outside the newest-N window.
/// </summary>
public sealed class DatabaseBackupIncrementalTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private string _tempRoot = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "scdb-incr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS inc (id INTEGER, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (1, 'a')");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }

        await _fixture.DisposeAsync();
    }

    private async Task ExecuteOnAsync(string databaseName, string sql)
    {
        var instance = _fixture.DatabaseRegistry!.GetDatabase(databaseName)!;
        await using var connection = await instance.GetConnectionAsync();
        connection.Database.ExecuteSQL(sql);
    }

    [Fact]
    public async Task Incremental_ChainOfTwo_ReconstructsTheLatestRows()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        var full = await service.CreateAsync("testdb");

        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (2, 'b')");
        var first = await service.CreateIncrementalAsync("testdb");
        Assert.Equal(DatabaseBackupService.IncrementalKind, first.Kind);
        Assert.Equal(full.Id, first.BaseId);

        // No baseId: an incremental measures against the newest backup, which is the previous incremental.
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (3, 'c')");
        var second = await service.CreateIncrementalAsync("testdb");
        Assert.Equal(first.Id, second.BaseId);

        var reconstructed = Path.Combine(_tempRoot, "chain");
        service.ReconstructAsync("testdb", second.Id, reconstructed);

        await _fixture.DatabaseRegistry!.RegisterDatabaseAsync("verify_chain", reconstructed, storageMode: "Directory");
        try
        {
            var verify = _fixture.DatabaseRegistry.GetDatabase("verify_chain")!;
            await using var connection = await verify.GetConnectionAsync();
            var rows = connection.Database.ExecuteQuery("SELECT id FROM inc ORDER BY id");

            Assert.Equal(3, rows.Count);
            Assert.Contains(rows, row => Convert.ToInt64(row["id"]) == 3L);
        }
        finally
        {
            await _fixture.DatabaseRegistry.UnregisterDatabaseAsync("verify_chain", gracefulTimeoutSeconds: 5);
        }
    }

    [Fact]
    public async Task Prune_KeepsTheBaseOfARetainedIncremental()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        var full = await service.CreateAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (2, 'b')");
        var incremental = await service.CreateIncrementalAsync("testdb");

        // Retention keeps the newest 1 backup; the full is not "newest" any more, but deleting it would leave an
        // incremental that can never be restored again.
        var deleted = service.Prune("testdb", 1);

        var remaining = service.List("testdb").Select(backup => backup.Id).ToList();
        Assert.Contains(full.Id, remaining);
        Assert.Contains(incremental.Id, remaining);
        Assert.Empty(deleted);

        var reconstructed = Path.Combine(_tempRoot, "pruned");
        service.ReconstructAsync("testdb", incremental.Id, reconstructed);
        Assert.True(Directory.Exists(reconstructed));
    }

    [Fact]
    public async Task Prune_StillDeletesOlderBackups_AndEveryRemainingDeltaStaysRestorable()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        await service.CreateAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (2, 'b')");
        await Task.Delay(5); // the manifest's timestamp is the ordering key
        await service.CreateIncrementalAsync("testdb");
        await Task.Delay(5);
        await service.CreateAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (3, 'c')");
        await Task.Delay(5);
        await service.CreateIncrementalAsync("testdb");

        var deleted = service.Prune("testdb", 2);

        Assert.NotEmpty(deleted);
        var remaining = service.List("testdb");
        Assert.Equal(2, remaining.Count);

        // The invariant retention owes the operator: every backup it keeps must be reconstructable.
        foreach (var delta in remaining.Where(backup => backup.Kind != DatabaseBackupService.FullKind))
        {
            service.ReconstructAsync("testdb", delta.Id, Path.Combine(_tempRoot, "remaining-" + delta.Id));
        }
    }

    [Fact]
    public async Task Incremental_ForASingleFileDatabase_ReconstructsTheLatestRows()
    {
        var singlePath = Path.Combine(_tempRoot, "single.scdb");
        await _fixture.DatabaseRegistry!.RegisterDatabaseAsync("single_db", singlePath, storageMode: "SingleFile");
        try
        {
            await ExecuteOnAsync("single_db", "CREATE TABLE s (id INTEGER, v TEXT)");
            await ExecuteOnAsync("single_db", "INSERT INTO s VALUES (1, 'a')");

            var service = new DatabaseBackupService(_fixture.DatabaseRegistry);
            var full = await service.CreateAsync("single_db");

            await ExecuteOnAsync("single_db", "INSERT INTO s VALUES (2, 'b')");
            var incremental = await service.CreateIncrementalAsync("single_db");
            Assert.Equal(full.Id, incremental.BaseId);

            await ExecuteOnAsync("single_db", "INSERT INTO s VALUES (3, 'c')");
            var second = await service.CreateIncrementalAsync("single_db");

            var reconstructed = Path.Combine(_tempRoot, "single-restored.scdb");
            service.ReconstructAsync("single_db", second.Id, reconstructed);

            await _fixture.DatabaseRegistry.RegisterDatabaseAsync("verify_single", reconstructed, storageMode: "SingleFile");
            try
            {
                var verify = _fixture.DatabaseRegistry.GetDatabase("verify_single")!;
                await using var connection = await verify.GetConnectionAsync();
                var rows = connection.Database.ExecuteQuery("SELECT id FROM s ORDER BY id");

                Assert.Equal(3, rows.Count);
                Assert.Contains(rows, row => Convert.ToInt64(row["id"]) == 3L);
            }
            finally
            {
                await _fixture.DatabaseRegistry.UnregisterDatabaseAsync("verify_single", gracefulTimeoutSeconds: 5);
            }
        }
        finally
        {
            await _fixture.DatabaseRegistry.UnregisterDatabaseAsync("single_db", gracefulTimeoutSeconds: 5);
        }
    }

    [Fact]
    public async Task CreateIncrementalAsync_WithoutAnyBackup_Throws()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateIncrementalAsync("testdb"));

        Assert.Contains("Take a full backup first", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateDifferentialAsync_BasedOnAnIncremental_IsRejected()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        await service.CreateAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (2, 'b')");
        var incremental = await service.CreateIncrementalAsync("testdb");

        // A differential measures against a full; only an incremental chains onto another delta.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateDifferentialAsync("testdb", incremental.Id));
    }

    [Fact]
    public async Task RestoreAsync_FromAnIncremental_ReplacesTheLiveDatabaseWithThatState()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        await service.CreateAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (2, 'b')");
        var incremental = await service.CreateIncrementalAsync("testdb");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO inc VALUES (3, 'c')");

        var restore = await service.RestoreAsync("testdb", incremental.Id);

        Assert.True(restore.Validated);
        Assert.False(restore.RolledBack);

        // The live database now holds the incremental's state: rows 1 and 2, not the row written after it.
        var instance = _fixture.DatabaseRegistry!.GetDatabase("testdb")!;
        await using var connection = await instance.GetConnectionAsync();
        var rows = connection.Database.ExecuteQuery("SELECT id FROM inc ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, row => Convert.ToInt64(row["id"]) == 3L);
    }
}
