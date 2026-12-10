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
            Assert.Contains("passwords", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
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
        Assert.Contains("passwords", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Nothing was exported and the current provider is still the one that was handed in.
        Assert.Empty(Directory.GetFiles(targetDirectory));
        Assert.Same(provider, switcher.CurrentProvider);
    }

    [Fact]
    public async Task Migrate_DirectoryToSingleFile_WithPasswords_CarriesSchemaRowsAndCatalogue()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "source-pw", "target-pw"))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, result.TablesCopied);
            Assert.Equal(2, result.RowsCopied);
        }

        // The target was created with its own password, so the source's password must not open it.
        Assert.ThrowsAny<Exception>(() => _factory.Create(targetPath, "source-pw"));

        var target = _factory.Create(targetPath, "target-pw");
        try
        {
            Assert.Equal(
                "first,second",
                string.Join(",", target.ExecuteQuery("SELECT body FROM notes ORDER BY id").Select(row => Convert.ToString(row["body"]))));
            Assert.Equal(2, target.ExecuteQuery("SELECT id FROM all_notes").Count);
            Assert.Contains(
                target.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes'"),
                row => Convert.ToString(row["index_name"]) == "idx_notes_body");

            // The CHECK travels as part of the schema: a violating row is still refused.
            Assert.ThrowsAny<Exception>(() => target.ExecuteSQL("INSERT INTO notes (id, body) VALUES (3, '')"));
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Migrate_UniqueIndexIntoASingleFileTarget_IsCarriedAndEnforced()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");

        var source = _factory.Create(sourcePath, "source-pw");
        try
        {
            source.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            source.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            source.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)");
            source.Flush();
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "source-pw", "target-pw"))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

            // A unique index used to be refused on a single-file target, because that layout could not enforce it. It can
            // now, so the index migrates and the target refuses a duplicate the same way the source does.
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, result.TablesCopied);
        }

        var reopened = _factory.Create(targetPath, "target-pw");
        try
        {
            Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')"));
            reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");
            Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM notes").Count);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Migrate_SingleFileToDirectory_WithPasswords_CarriesSchemaRowsAndCatalogue()
    {
        var sourcePath = Path.Combine(_root, "source.scdb");
        var targetPath = Path.Combine(_root, "target");
        SeedDatabase(() =>
        {
            var options = DatabaseOptions.CreateSingleFileDefault(enableEncryption: true);
            options.EncryptionPassword = "source-pw";
            return _factory.CreateWithOptions(sourcePath, "source-pw", options);
        });

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "source-pw", "target-pw"))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(2, result.RowsCopied);
        }

        // A directory database derives its key from the password, so the only password that opens it is the target's.
        Assert.ThrowsAny<Exception>(() => _factory.Create(targetPath, "source-pw"));

        var target = _factory.Create(targetPath, "target-pw");
        try
        {
            Assert.Equal(2, target.ExecuteQuery("SELECT body FROM notes").Count);
            Assert.Contains(((IMetadataProvider)target).GetViews(), view => view.Name == "all_notes");
            Assert.ThrowsAny<Exception>(() => target.ExecuteSQL("INSERT INTO notes (id, body) VALUES (3, '')"));
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Migrate_WhenTheTargetAlreadyExists_IsRefusedAndTheTargetIsUntouched()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "existing");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        var existing = _factory.Create(targetPath, "existing-pw");
        try
        {
            existing.ExecuteSQL("CREATE TABLE keep (id INTEGER PRIMARY KEY)");
            existing.Flush();
        }
        finally
        {
            (existing as IDisposable)?.Dispose();
        }

        using var migrator = new ScdbMigrator(sourcePath, targetPath, "source-pw", "target-pw");
        var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

        Assert.False(result.Success);
        Assert.Contains("already exists", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // The existing database still opens with its own password and still holds its own table.
        var reopened = _factory.Create(targetPath, "existing-pw");
        try
        {
            Assert.Contains(((IMetadataProvider)reopened).GetTables(), table => table.Name == "keep");
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Migrate_WithTheWrongSourcePassword_FailsAndLeavesNoTarget()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "not-the-password", "target-pw"))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });

            Assert.False(result.Success);
        }

        // A half-written target would be worse than none.
        Assert.False(File.Exists(targetPath));

        // And the source is untouched.
        var source = _factory.Create(sourcePath, "source-pw");
        try
        {
            Assert.Equal(2, source.ExecuteQuery("SELECT body FROM notes").Count);
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task MigrateToSingleFile_ThroughDatabaseMigrator_ProducesATargetThatHoldsTheTables()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        // The instance-level migration methods live on the concrete Database, not on IDatabase.
        var source = (Database)_factory.Create(sourcePath, "source-pw");
        try
        {
            var result = await source.MigrateToSingleFileAsync(targetPath, "source-pw");

            // This is the public API behind the old block copy, which streamed *.dat files and reported Success = true for
            // a .scdb that opened with no tables. It now runs the logical copy, so "success" means the tables are there.
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, result.FilesMigrated);

            var target = _factory.Create(targetPath, "source-pw");
            try
            {
                Assert.Equal(2, target.ExecuteQuery("SELECT body FROM notes").Count);
            }
            finally
            {
                (target as IDisposable)?.Dispose();
            }

            // The validator compares the two logically — tables, row counts and views — instead of comparing blocks, which
            // cannot correspond between the layouts.
            var validation = await source.ValidateAgainstAsync(targetPath, "source-pw");
            Assert.True(validation.IsValid, string.Join("; ", validation.Differences));
            Assert.True(validation.BlocksValidated >= 1, "The comparison covered at least the table that holds rows.");
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The database every migration case copies: two rows, a CHECK, an explicit (non-unique) index and a view.
    /// <para>
    /// The index is deliberately not UNIQUE so the shared cases copy a database whose constraints both layouts enforce
    /// identically; a unique index into a single-file target is its own case —
    /// <see cref="Migrate_UniqueIndexIntoASingleFileTarget_IsCarriedAndEnforced"/>.
    /// </para>
    /// </summary>
    private static void SeedDatabase(Func<IDatabase> open)
    {
        var database = open();
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT CHECK (length(body) > 0))");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");
            database.ExecuteSQL("CREATE INDEX idx_notes_body ON notes(body)");
            database.ExecuteSQL("CREATE VIEW all_notes AS SELECT id, body FROM notes");
            database.Flush();
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }
}
