// <copyright file="DatabaseBackupServiceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Linq;
using System.Text.Json;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Tenancy;
using Xunit;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// <see cref="DatabaseBackupService"/>: a backup flushes the live engine, copies the database path and writes a
/// manifest. These cases run that against the fixture's hosted database and pin what the service does for a full
/// backup — including that the shape of the copy follows the live engine's layout, not the path extension. The delta
/// kinds and retention invariants live in <see cref="DatabaseBackupIncrementalTests"/>.
/// </summary>
public sealed class DatabaseBackupServiceTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS items (id INTEGER PRIMARY KEY, label TEXT)");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO items VALUES (1, 'first')");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task CreateAsync_CopiesTheDatabaseAndWritesAManifest()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        var backup = await service.CreateAsync("testdb");

        Assert.Equal("testdb", backup.Database);
        Assert.Equal(DatabaseBackupService.FullKind, backup.Kind);
        Assert.True(backup.SizeBytes > 0, "the copied database must not be empty");

        // The layout decides the shape: a directory database copies as a directory, a .scdb as one file.
        Assert.True(
            Directory.Exists(backup.Path) || File.Exists(backup.Path),
            $"expected the copied database at {backup.Path}");
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(backup.Path)!, "manifest.json")));
    }

    [Fact]
    public async Task BackupManifest_StaysReadableInBothDirections_AcrossTheBaseIdAddition()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        var backup = await service.CreateAsync("testdb");
        var manifestPath = Path.Combine(Path.GetDirectoryName(backup.Path)!, "manifest.json");
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        // 1. New manifest → an old reader (2.3.x, which had no `baseId` property) must still read it: the extra
        //    member is additive and ignored, so a server downgrade cannot lose the backup list.
        var legacyView = JsonSerializer.Deserialize<PreBaseIdManifest>(File.ReadAllText(manifestPath), jsonOptions);
        Assert.NotNull(legacyView);
        Assert.Equal(backup.Id, legacyView.Id);
        Assert.Equal(backup.Path, legacyView.Path);

        // 2. Old manifest → this version must read it: a file written before `baseId` existed has no such member,
        //    which deserializes to null and means "full", so it lists and restores exactly as before.
        var legacyJson = JsonSerializer.Serialize(
            new { id = backup.Id, database = "testdb", kind = "full", createdUtc = backup.CreatedUtc, sizeBytes = backup.SizeBytes, path = backup.Path },
            jsonOptions);
        await File.WriteAllTextAsync(manifestPath, legacyJson);

        var listed = service.List("testdb").Single(entry => entry.Id == backup.Id);
        Assert.Null(listed.BaseId);
        Assert.Equal(DatabaseBackupService.FullKind, listed.Kind);

        var restore = await service.RestoreAsync("testdb", backup.Id);
        Assert.True(restore.Validated);
        Assert.False(restore.RolledBack);
    }

    /// <summary>The exact manifest shape the 2.3.x server wrote: no <c>baseId</c> member at all.</summary>
    private sealed record PreBaseIdManifest(
        string Id,
        string Database,
        string Kind,
        DateTimeOffset CreatedUtc,
        long SizeBytes,
        string Path);

    [Fact]
    public async Task CreateAsync_DirectoryDatabaseNamedScdb_CopiesItAsADirectory()
    {
        // The shipped smoke configuration points a Directory-mode database at `smokedb.scdb`, so the extension says
        // "single file" while the engine hosts a directory. Deriving the copy shape from the extension failed with
        // "Access to the path … is denied" (copying a directory as a file); the live layout must decide.
        var root = Path.Combine(Path.GetTempPath(), "scdb-directory-named-" + Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "named.scdb");
        Directory.CreateDirectory(root);
        await _fixture.DatabaseRegistry!.RegisterDatabaseAsync("named_db", databasePath, storageMode: "Directory");
        try
        {
            var instance = _fixture.DatabaseRegistry.GetDatabase("named_db")!;
            Assert.Equal(StorageLayout.Directory, instance.Layout);

            var service = new DatabaseBackupService(_fixture.DatabaseRegistry);
            var backup = await service.CreateAsync("named_db");

            Assert.True(Directory.Exists(backup.Path), $"expected a directory copy at {backup.Path}");
            Assert.False(File.Exists(backup.Path));
            Assert.True(backup.SizeBytes > 0);
        }
        finally
        {
            await _fixture.DatabaseRegistry.UnregisterDatabaseAsync("named_db", gracefulTimeoutSeconds: 5);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task List_ReturnsTheNewestBackupFirst()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        var first = await service.CreateAsync("testdb");
        await Task.Delay(5);
        var second = await service.CreateAsync("testdb");

        var backups = service.List("testdb");

        Assert.Contains(backups, candidate => candidate.Id == first.Id);
        Assert.Contains(backups, candidate => candidate.Id == second.Id);
        Assert.Equal(second.Id, backups[0].Id);
    }

    [Fact]
    public void List_ForAHostedDatabaseWithoutBackups_IsEmpty()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        Assert.Empty(service.List("testdb"));
    }

    [Fact]
    public async Task CreateAsync_ForAnUnknownDatabase_Throws()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync("does_not_exist"));
    }

    [Fact]
    public async Task RestoreAsync_PutsTheBackedUpRowsBack()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        var backup = await service.CreateAsync("testdb");

        // Change the live database after the backup, so a successful restore is observable.
        _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database
            .ExecuteSQL("INSERT INTO items VALUES (99, 'after-backup')");

        var result = await service.RestoreAsync("testdb", backup.Id);

        Assert.True(result.Validated);
        Assert.False(result.RolledBack);
        Assert.Equal("testdb", result.Database);
        Assert.Equal(backup.Id, result.BackupId);

        var restored = _fixture.DatabaseRegistry!.GetDatabase("testdb")!;
        var rows = restored.Database.ExecuteQuery("SELECT id, label FROM items ORDER BY id");

        Assert.Contains(rows, row => Convert.ToString(row["label"]) == "first");
        Assert.DoesNotContain(rows, row => Convert.ToInt64(row["id"]) == 99L);
    }

    [Fact]
    public async Task Prune_RetainsOnlyTheNewestBackups()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        var oldest = await service.CreateAsync("testdb");
        await Task.Delay(5);
        var middle = await service.CreateAsync("testdb");
        await Task.Delay(5);
        var newest = await service.CreateAsync("testdb");

        var deleted = service.Prune("testdb", keep: 2);

        var remaining = service.List("testdb");
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, backup => backup.Id == newest.Id);
        Assert.Contains(remaining, backup => backup.Id == middle.Id);
        Assert.DoesNotContain(remaining, backup => backup.Id == oldest.Id);
        Assert.Contains(oldest.Id, deleted);
    }

    [Fact]
    public void Prune_WithKeepZero_DeletesNothing()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        Assert.Empty(service.Prune("testdb", keep: 0));
    }

    [Fact]
    public async Task RestoreAsync_ForAnUnknownBackup_Throws()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RestoreAsync("testdb", "does-not-exist"));
    }
}
