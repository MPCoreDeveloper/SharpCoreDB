// <copyright file="ScdbMigratorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using MigrationProgress = SharpCoreDB.Storage.Scdb.MigrationProgress;
using Xunit;

/// <summary>
/// Tests for <see cref="ScdbMigrator"/>.
/// <para>
/// The original cases here pinned "migration succeeds" for the directory → <c>.scdb</c> block copy — without ever opening
/// the target. Measured against 2.3.8, that copy produced a <c>.scdb</c> whose <c>GetTables()</c> was empty while the
/// result said <c>Success = true</c> (the layouts are not block-compatible; see <see cref="ScdbMigrator"/>), so the cases
/// now pin the refusal and the invariants that still hold — nothing written, nothing lost, the source still readable.
/// A logical migration (schema + rows through the public API) is an open feature, not a silently broken one.
/// </para>
/// </summary>
public sealed class ScdbMigratorTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _sourceDir;
    private readonly string _targetPath;

    public ScdbMigratorTests(ITestOutputHelper output)
    {
        _output = output;
        _sourceDir = Path.Combine(Path.GetTempPath(), $"migrator_source_{Guid.NewGuid():N}");
        _targetPath = Path.Combine(Path.GetTempPath(), $"migrator_target_{Guid.NewGuid():N}.scdb");
        
        // Create source directory
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose()
    {
        CleanupTestFiles();
    }
    
    private void CleanupTestFiles()
    {
        try
        {
            if (Directory.Exists(_sourceDir))
            {
                Directory.Delete(_sourceDir, recursive: true);
            }
            
            if (File.Exists(_targetPath))
            {
                File.Delete(_targetPath);
            }
            
            // Clean up backup directories
            var backupDirs = Directory.GetDirectories(Path.GetTempPath(), $"migrator_source_*_backup_*");
            foreach (var dir in backupDirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Fact]
    public async Task Migrate_EmptyDatabase_IsRefusedWithoutWritingATarget()
    {
        using var migrator = new ScdbMigrator(_sourceDir, _targetPath);

        var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

        _output.WriteLine(result.ToString());
        Assert.False(result.Success);
        Assert.Contains("not block-compatible", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, result.BlocksMigrated);
        Assert.False(File.Exists(_targetPath), "A refused migration must not leave a target behind");
    }

    [Fact]
    public async Task Migrate_WithBlocks_IsStillRefusedBecauseTheLayoutsAreNotBlockCompatible()
    {
        // A directory that holds blocks is exactly the case the old implementation "migrated" into an empty .scdb: the
        // engine's table directory is only written by its own DDL, so copied blocks cannot become tables.
        var options = new DatabaseOptions { StorageMode = StorageMode.Directory };
        using (var source = DirectoryStorageProvider.Open(_sourceDir, options))
        {
            await source.WriteBlockAsync("block1", new byte[] { 1, 2, 3 });
            await source.WriteBlockAsync("block2", new byte[] { 4, 5, 6, 7, 8 });
            await source.WriteBlockAsync("block3", new byte[] { 9, 10, 11, 12 });
            await source.FlushAsync();
        }

        using var migrator = new ScdbMigrator(_sourceDir, _targetPath);

        var result = await migrator.MigrateAsync(new MigrationOptions
        {
            CreateBackup = false,
            ValidateAfterMigration = true,
        });

        _output.WriteLine(result.ToString());
        Assert.False(result.Success);
        Assert.Equal(0, result.BlocksMigrated);
        Assert.False(File.Exists(_targetPath));
    }

    [Fact]
    public async Task Migrate_WithProgress_ReportsTheRefusal()
    {
        var options = new DatabaseOptions { StorageMode = StorageMode.Directory };
        using (var source = DirectoryStorageProvider.Open(_sourceDir, options))
        {
            for (int i = 0; i < 10; i++)
            {
                await source.WriteBlockAsync($"block_{i}", new byte[100]);
            }
            await source.FlushAsync();
        }

        var progressLock = new Lock();
        var progressReports = new List<MigrationProgress>();
        IProgress<MigrationProgress> progress = new SynchronousProgress<MigrationProgress>(p =>
        {
            lock (progressLock)
            {
                progressReports.Add(p);
            }
        });

        using var migrator = new ScdbMigrator(_sourceDir, _targetPath);

        var result = await migrator.MigrateAsync(new MigrationOptions
        {
            CreateBackup = false,
            Progress = progress,
            BatchSize = 5,
        });

        // Progress is synchronous here, so the reporter has already run.
        List<MigrationProgress> localReports;
        lock (progressLock)
        {
            localReports = [.. progressReports];
        }

        _output.WriteLine($"Progress reports: {localReports.Count}");
        foreach (var p in localReports)
        {
            _output.WriteLine($"  {p.Message} - {p.PercentComplete:F1}%");
        }

        Assert.False(result.Success);
        Assert.Contains(localReports, report => report.Message.Contains("refused", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reports synchronously. <see cref="Progress{T}"/> posts its callbacks to the captured context or the thread pool, so
    /// an assertion right after the call would race with the very report it is checking.
    /// </summary>
    /// <typeparam name="T">The reported value.</typeparam>
    /// <param name="report">The action to run for every report.</param>
    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        /// <inheritdoc/>
        public void Report(T value) => report(value);
    }

    [Fact]
    public async Task ValidateSource_ValidDatabase_ReturnsValid()
    {
        // Arrange
        var options = new DatabaseOptions { StorageMode = StorageMode.Directory };
        using (var source = DirectoryStorageProvider.Open(_sourceDir, options))
        {
            await source.WriteBlockAsync("test", new byte[] { 1, 2, 3 });
            await source.FlushAsync();
        }
        
        using var migrator = new ScdbMigrator(_sourceDir, _targetPath);

        // Act
        var result = await migrator.ValidateSourceAsync();

        // Assert
        Assert.True(result.IsValid);
        Assert.Equal(1, result.TotalBlocks);
    }

    [Fact]
    public void Constructor_NonexistentSource_ThrowsDirectoryNotFound()
    {
        // Arrange
        var nonexistentDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

        // Act & Assert
        Assert.Throws<DirectoryNotFoundException>(() => 
            new ScdbMigrator(nonexistentDir, _targetPath));
    }

    [Fact]
    public async Task Migrate_WithBackup_WritesNothingAtAll()
    {
        var options = new DatabaseOptions { StorageMode = StorageMode.Directory };
        using (var source = DirectoryStorageProvider.Open(_sourceDir, options))
        {
            await source.WriteBlockAsync("test", new byte[] { 1, 2, 3 });
            await source.FlushAsync();
        }

        using var migrator = new ScdbMigrator(_sourceDir, _targetPath);

        var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = true });

        Assert.False(result.Success);

        // Nothing was attempted, so there is neither a backup nor a target — and the source is untouched.
        Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), $"migrator_source_*_backup_*"));
        Assert.False(File.Exists(_targetPath));
        Assert.True(File.Exists(Path.Combine(_sourceDir, "test.dat")));
    }
}
