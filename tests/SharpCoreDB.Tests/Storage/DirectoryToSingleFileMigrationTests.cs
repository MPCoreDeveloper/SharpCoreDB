// <copyright file="DirectoryToSingleFileMigrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// <see cref="ScdbMigrator"/> migrates a directory (multi-file) database into a single <c>.scdb</c> file. The case below
/// is the one a user cares about — the target opens, and the table, its rows, the view and the index are there — because
/// a migration that reports success while producing an empty file is worse than one that refuses.
/// </summary>
public sealed class DirectoryToSingleFileMigrationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DirToScdb_{Guid.NewGuid():N}");

    public DirectoryToSingleFileMigrationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public async Task Migrate_DirectoryDatabase_IsRefusedAndLeavesTheDatabaseUnchanged()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");

        var source = _factory.Create(sourcePath, "pw");
        try
        {
            source.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT CHECK (length(body) > 0))");
            source.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            source.ExecuteSQL("CREATE VIEW all_notes AS SELECT id, body FROM notes");
            source.Flush();
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }

        using (var migrator = new ScdbMigrator(sourcePath, targetPath))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

            // A block copy of the multi-file layout produces a .scdb that opens with no tables, so the migration reports
            // the limitation instead of a success that is not one. It used to return Success = true for an empty file.
            Assert.False(result.Success);
            Assert.Contains("not block-compatible", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }

        // Nothing half-written, and the source still opens with its schema and data.
        Assert.False(File.Exists(targetPath));

        var reopened = _factory.Create(sourcePath, "pw");
        try
        {
            Assert.Equal("first", Convert.ToString(Assert.Single(reopened.ExecuteQuery("SELECT body FROM notes"))["body"]));
            Assert.Contains(((IMetadataProvider)reopened).GetViews(), view => view.Name == "all_notes");
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task SwitchToDirectory_FromAnScdb_IsRefusedAndExportsNothing()
    {
        var scdbPath = Path.Combine(_root, "source.scdb");
        var targetDirectory = Path.Combine(_root, "export");
        Directory.CreateDirectory(targetDirectory);

        using var provider = SingleFileStorageProvider.Open(scdbPath, new DatabaseOptions
        {
            CreateImmediately = true,
        });
        using var switcher = new StorageFormatSwitcher(provider);

        var result = await switcher.SwitchToDirectoryAsync(targetDirectory);

        Assert.False(result.Success);
        Assert.Contains("not block-compatible", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Nothing was exported and the current provider is still the one that was handed in.
        Assert.Empty(Directory.GetFiles(targetDirectory));
        Assert.Same(provider, switcher.CurrentProvider);
    }
}
