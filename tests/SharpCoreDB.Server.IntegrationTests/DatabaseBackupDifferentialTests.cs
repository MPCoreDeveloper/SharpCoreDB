// <copyright file="DatabaseBackupDifferentialTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #612: mode-aware differential backups. The fixture's <c>testdb</c> is a directory-mode database, so this covers
/// the directory branch: full backup, more writes, a per-file differential, reconstruct the directory, and verify the
/// reconstructed database opens with both rows.
/// </summary>
public sealed class DatabaseBackupDifferentialTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private string _tempRoot = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _tempRoot = Path.Combine(Path.GetTempPath(), "scdb-diff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS dit (id INTEGER, v TEXT)");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO dit VALUES (1, 'a')");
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

    [Fact]
    public async Task Differential_ForADirectoryDatabase_ReconstructsTheNewRows()
    {
        var service = new DatabaseBackupService(_fixture.DatabaseRegistry!);
        var full = await service.CreateAsync("testdb");

        // Change the database after the full backup.
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO dit VALUES (2, 'b')");

        var differential = await service.CreateDifferentialAsync("testdb", full.Id);

        Assert.Equal(DatabaseBackupService.DifferentialKind, differential.Kind);
        Assert.Equal(full.Id, differential.BaseId);

        var reconstructed = Path.Combine(_tempRoot, "reconstructed");
        service.ReconstructAsync("testdb", differential.Id, reconstructed);

        await _fixture.DatabaseRegistry!.RegisterDatabaseAsync("verify_dir", reconstructed, storageMode: "Directory");
        try
        {
            var verify = _fixture.DatabaseRegistry.GetDatabase("verify_dir")!;
            await using var connection = await verify.GetConnectionAsync();
            var rows = connection.Database.ExecuteQuery("SELECT id FROM dit ORDER BY id");

            Assert.Contains(rows, row => Convert.ToInt64(row["id"]) == 1L);
            Assert.Contains(rows, row => Convert.ToInt64(row["id"]) == 2L);
        }
        finally
        {
            await _fixture.DatabaseRegistry.UnregisterDatabaseAsync("verify_dir", gracefulTimeoutSeconds: 5);
        }
    }
}
