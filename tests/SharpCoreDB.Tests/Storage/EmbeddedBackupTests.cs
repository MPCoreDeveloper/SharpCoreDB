// <copyright file="EmbeddedBackupTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #660: the embedded engine had no backup API at all — a database consumed in-process could only be backed up
/// by copying files, with no stated guarantee about consistency while the engine held the file open. These cases pin
/// the two guarantees the API names: <see cref="BackupMode.LogicalCopy"/> produces a portable, constraint-checked copy
/// in either direction, and <see cref="BackupMode.Snapshot"/> either produces a consistent copy or refuses with the
/// reason — never a silently torn copy.
/// </summary>
public sealed class EmbeddedBackupTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Backup660_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public EmbeddedBackupTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void LogicalCopy_DirectoryToSingleFile_CopiesTablesRowsViewsProceduresAndChecks()
    {
        var sourcePath = Path.Combine(this._root, "source_dir");
        CreateSourceDatabase(sourcePath);

        var targetPath = Path.Combine(this._root, "backup.scdb");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw_backup");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.TablesCopied);
        Assert.Equal(2L, result.RowsCopied);
        Assert.Equal(Path.GetFullPath(targetPath), result.TargetPath);

        var backup = OpenSingleFile(targetPath, "pw_backup");
        Assert.Equal(2, backup.ExecuteQuery("SELECT id FROM employees").Count);
        Assert.Single(((IMetadataProvider)backup).GetViews(), view => view.Name == "high_earners");
        Assert.Single(((IMetadataProvider)backup).GetProcedures(), procedure => procedure.Name == "set_salary");
        Assert.Contains(
            ((IMetadataProvider)backup).GetConstraints("employees"),
            constraint => constraint.Kind == ConstraintKind.Check);
    }

    [Fact]
    public void LogicalCopy_SingleFileToDirectory_CopiesTheSameContent()
    {
        var sourcePath = Path.Combine(this._root, "source.scdb");
        var source = OpenSingleFile(sourcePath, "pw");
        CreateSchemaObjects(source);
        source.Flush();
        (source as IDisposable)?.Dispose();
        this._opened.Remove(source);

        var targetPath = Path.Combine(this._root, "backup_dir");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw_backup");

        Assert.True(result.Success, result.ErrorMessage);

        var backup = OpenDirectory(targetPath, "pw_backup");
        Assert.Equal(2, backup.ExecuteQuery("SELECT id FROM employees").Count);
        Assert.Single(((IMetadataProvider)backup).GetViews(), view => view.Name == "high_earners");
        Assert.Single(((IMetadataProvider)backup).GetProcedures(), procedure => procedure.Name == "set_salary");
    }

    private IDatabase OpenSingleFile(string path, string password)
    {
        var db = _factory.CreateWithOptions(path, password, DatabaseOptions.CreateSingleFileDefault());
        this._opened.Add(db);
        return db;
    }

    private IDatabase OpenDirectory(string path, string password)
    {
        var db = _factory.Create(path, password);
        this._opened.Add(db);
        return db;
    }

    private void CreateSourceDatabase(string path)
    {
        var db = OpenDirectory(path, "pw");
        CreateSchemaObjects(db);
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }

    private static void CreateSchemaObjects(IDatabase db)
    {
        db.ExecuteSQL(
            "CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER CHECK (salary >= 0))");
        db.ExecuteSQL("INSERT INTO employees (id, name, salary) VALUES (1, 'Ada', 100)");
        db.ExecuteSQL("INSERT INTO employees (id, name, salary) VALUES (2, 'Linus', 200)");
        db.ExecuteSQL("CREATE VIEW high_earners AS SELECT id, name FROM employees WHERE salary > 150");
        db.ExecuteSQL(
            "CREATE PROCEDURE set_salary @emp_id INTEGER, @new_sal INTEGER "
            + "BEGIN UPDATE employees SET salary = @new_sal WHERE id = @emp_id END");
    }

    [Fact]
    public void CreateBackup_WithAWrongSourcePassword_FailsAndWritesNothing()
    {
        var sourcePath = Path.Combine(this._root, "wrongpw_dir");
        CreateSourceDatabase(sourcePath);

        var targetPath = Path.Combine(this._root, "wrongpw_backup.scdb");
        var result = _factory.CreateBackup(sourcePath, "not-the-password", targetPath, "pw_backup");

        Assert.False(result.Success);
        Assert.Contains("password", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(targetPath));
        Assert.Null(result.TargetPath);
    }

    [Fact]
    public void CreateBackup_WhenTheTargetExists_FailsAndLeavesThatDatabaseUntouched()
    {
        var sourcePath = Path.Combine(this._root, "existing_src");
        CreateSourceDatabase(sourcePath);

        var targetPath = Path.Combine(this._root, "existing_target.scdb");
        var target = OpenSingleFile(targetPath, "pw_target");
        target.ExecuteSQL("CREATE TABLE keep_me (id INTEGER PRIMARY KEY)");
        target.ExecuteSQL("INSERT INTO keep_me (id) VALUES (7)");
        target.Flush();
        (target as IDisposable)?.Dispose();
        this._opened.Remove(target);

        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw_target");

        Assert.False(result.Success);
        Assert.Contains("already exists", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // The existing database is still there, with its own content — a failed backup never overwrites.
        var reopened = OpenSingleFile(targetPath, "pw_target");
        Assert.Single(reopened.ExecuteQuery("SELECT id FROM keep_me"));
    }

    [Fact]
    public void Snapshot_OnAClosedSingleFileDatabase_ProducesAConsistentCopy()
    {
        var sourcePath = Path.Combine(this._root, "snap_src.scdb");
        var source = OpenSingleFile(sourcePath, "pw");
        source.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT)");
        source.ExecuteSQL("INSERT INTO employees (id, name) VALUES (1, 'Ada')");
        source.Flush();
        (source as IDisposable)?.Dispose();
        this._opened.Remove(source);

        var targetPath = Path.Combine(this._root, "snap_copy.scdb");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw", BackupMode.Snapshot);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new FileInfo(sourcePath).Length, new FileInfo(targetPath).Length);

        // A snapshot keeps the layout and the key material, so the copy opens with the source's password.
        var copy = OpenSingleFile(targetPath, "pw");
        Assert.Equal("Ada", Convert.ToString(Assert.Single(copy.ExecuteQuery("SELECT name FROM employees"))["name"]));
    }

    [Fact]
    public void Snapshot_WithDifferentTargetPassword_RekeysAndReportsCounts()
    {
        var sourcePath = Path.Combine(this._root, "snap_rekey_src.scdb");
        var source = OpenSingleFile(sourcePath, "pw");
        source.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT)");
        source.ExecuteSQL("INSERT INTO employees (id, name) VALUES (1, 'Ada')");
        source.ExecuteSQL("INSERT INTO employees (id, name) VALUES (2, 'Linus')");
        source.Flush();
        (source as IDisposable)?.Dispose();
        this._opened.Remove(source);

        var targetPath = Path.Combine(this._root, "snap_rekey_copy.scdb");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "bpw", BackupMode.Snapshot);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.TablesCopied);
        Assert.Equal(2L, result.RowsCopied);

        var copy = OpenSingleFile(targetPath, "bpw");
        Assert.Equal(2, copy.ExecuteQuery("SELECT id FROM employees").Count);
        Assert.ThrowsAny<Exception>(() => _factory.CreateWithOptions(
            targetPath, "pw", DatabaseOptions.CreateSingleFileDefault(enableEncryption: true)));
    }

    [Fact]
    public void Snapshot_WhileTheDatabaseIsOpen_IsRefusedWithTheReason()
    {
        var sourcePath = Path.Combine(this._root, "snap_open.scdb");
        var source = OpenSingleFile(sourcePath, "pw");
        source.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY)");

        var targetPath = Path.Combine(this._root, "snap_open_copy.scdb");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw", BackupMode.Snapshot);

        Assert.False(result.Success);
        Assert.Contains("open by another handle", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(targetPath));
    }

    [Fact]
    public void Snapshot_OfADirectoryDatabase_IsRefusedWithTheLogicalCopyHint()
    {
        var sourcePath = Path.Combine(this._root, "snap_dir");
        CreateSourceDatabase(sourcePath);

        var targetPath = Path.Combine(this._root, "snap_dir_copy");
        var result = _factory.CreateBackup(sourcePath, "pw", targetPath, "pw", BackupMode.Snapshot);

        Assert.False(result.Success);
        Assert.Contains("cannot be snapshotted consistently", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("LogicalCopy", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(Directory.Exists(targetPath));
    }

    [Fact]
    public void CreateBackup_FromAnOpenHandle_CopiesThroughTheEngine()
    {
        var source = OpenDirectory(Path.Combine(this._root, "handle_src"), "pw");
        CreateSchemaObjects(source);

        var targetPath = Path.Combine(this._root, "handle_backup.scdb");
        var result = _factory.CreateBackup(source, targetPath, "pw_backup");

        Assert.True(result.Success, result.ErrorMessage);

        var backup = OpenSingleFile(targetPath, "pw_backup");
        Assert.Equal(2, backup.ExecuteQuery("SELECT id FROM employees").Count);
        Assert.Single(((IMetadataProvider)backup).GetProcedures());
    }
}
