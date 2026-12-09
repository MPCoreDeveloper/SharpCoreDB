// <copyright file="StorageLayoutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.Server.Core;
using Xunit;

/// <summary>
/// Pins the authoritative storage layout exposed by <see cref="DatabaseInstance.Layout"/> (issue #612), read from the
/// live engine's <c>StorageMode</c>. A database built from the directory engine (the default, <c>Directory</c>) is
/// <see cref="StorageLayout.Directory"/> even when its path ends in <c>.scdb</c>; a database with
/// <c>StorageMode = "SingleFile"</c> is a real single <c>.scdb</c> file and reports
/// <see cref="StorageLayout.SingleFile"/>. Backup and restore route by this fact, not the extension.
/// </summary>
public sealed class StorageLayoutTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "scdb-layout-" + Guid.NewGuid().ToString("N"));

    public StorageLayoutTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Instance_DirectoryMode_HostingScdbNamedPath_IsDirectory()
    {
        var dbPath = Path.Combine(_root, "tenant.scdb");
        var config = new DatabaseInstanceConfiguration
        {
            Name = "tenant",
            DatabasePath = dbPath,
            StorageMode = "Directory",
            ConnectionPoolSize = 1,
        };

        await using var instance = new DatabaseInstance(config, NullLogger<DatabaseInstance>.Instance);
        await instance.InitializeAsync();

        // Directory mode builds the directory engine even for a `.scdb`-suffixed path.
        Assert.Equal(StorageLayout.Directory, instance.Layout);
        Assert.Equal(StorageLayout.Directory, StorageLayoutRules.For(instance.Database));
        Assert.Equal(StorageLayout.Directory, StorageLayoutRules.For(null));
        Assert.True(Directory.Exists(dbPath));
        Assert.False(File.Exists(dbPath));
    }

    [Fact]
    public async Task Instance_SingleFileMode_HostsRealScdbFile()
    {
        var dbPath = Path.Combine(_root, "single.scdb");
        var config = new DatabaseInstanceConfiguration
        {
            Name = "single",
            DatabasePath = dbPath,
            StorageMode = "SingleFile",
            ConnectionPoolSize = 1,
        };

        await using var instance = new DatabaseInstance(config, NullLogger<DatabaseInstance>.Instance);
        await instance.InitializeAsync();

        // Honouring StorageMode: the server now hosts a real single `.scdb` file for the single-file mode.
        Assert.Equal(StorageLayout.SingleFile, instance.Layout);
        Assert.Equal(StorageLayout.SingleFile, StorageLayoutRules.For(instance.Database));
        Assert.Equal(SharpCoreDB.StorageMode.SingleFile, instance.Database.StorageMode);
        Assert.True(File.Exists(dbPath));
        Assert.False(Directory.Exists(dbPath));
    }

    [Fact]
    public async Task Factory_SingleFile_ProducesSingleFileDatabase_ReportingSingleFileMode()
    {
        // Proves the mapping `IDatabase.StorageMode == SingleFile => StorageLayout.SingleFile` that `Layout` uses,
        // and that the engine can actually materialise a single `.scdb` — the capability the server now hosts for a
        // database configured with StorageMode = StorageModeNames.SingleFile (#612).
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<SharpCoreDB.DatabaseFactory>();

        var path = Path.Combine(_root, "single.scdb");
        var options = SharpCoreDB.DatabaseOptions.CreateSingleFileDefault();

        var database = factory.CreateWithOptions(path, "test-master-password", options);
        try
        {
            Assert.Equal(SharpCoreDB.StorageMode.SingleFile, database.StorageMode);
            Assert.Equal(StorageLayout.SingleFile, StorageLayoutRules.For(database));
            Assert.True(File.Exists(path));
            Assert.False(Directory.Exists(path));

            // Single-file storage uses its own WAL, so the storage-transaction seam is a no-op there (IDatabase
            // default implementations). Calling them exercises the defaults and proves a single-file host tolerates
            // the server's per-session transaction calls.
            database.BeginStorageTransactionOnly();
            database.CommitStorageTransaction();
            database.RollbackStorageTransaction();
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
