// <copyright file="SingleFileAlterTableTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Single-file <c>ALTER TABLE</c> used to change the in-memory table only: `ADD COLUMN`/`DROP COLUMN`/`RENAME COLUMN`
/// left the persisted column block untouched and `RENAME TO` moved a dictionary entry, so a reopen lost every one of
/// them and rows written through the altered shape decoded against the old one. These cases pin that the schema, the
/// rows and (for a rename) the name-keyed blocks all move together (issue #546 follow-up).
/// </summary>
public sealed class SingleFileAlterTableTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Alter546_{Guid.NewGuid():N}");
    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    public SingleFileAlterTableTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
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

    private string NewPath() => Path.Combine(_root, $"alter_{Guid.NewGuid():N}.scdb");

    private IDatabase Open(string path, bool fixedWidth = false)
    {
        var options = DatabaseOptions.CreateSingleFileDefault();
        if (fixedWidth)
        {
            options.DatabaseConfig = new DatabaseConfig { FixedWidthRecordLayout = true };
        }

        var db = _factory.CreateWithOptions(path, "pw", options);
        _opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        _opened.Remove(db);
        ((IDisposable)db).Dispose();
    }

    [Fact]
    public void AddColumn_WithDefault_SurvivesReopenAndFillsExistingRows()
    {
        var path = NewPath();
        var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'x')");

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'added'");

        Assert.Equal("added", db.ExecuteQuery("SELECT b FROM t").Single()["b"]);

        Close(db);
        var reopened = Open(path);

        Assert.Contains(((IMetadataProvider)reopened).GetColumns("t"), c => c.Name == "b");
        Assert.Equal("added", reopened.ExecuteQuery("SELECT b FROM t").Single()["b"]);

        reopened.ExecuteSQL("INSERT INTO t (id, a) VALUES (2, 'y')");
        Assert.Equal(
            new[] { "added", "added" },
            reopened.ExecuteQuery("SELECT b FROM t ORDER BY id").Select(r => (string)r["b"]));
    }

    [Fact]
    public void AddColumn_NotNullWithoutDefault_OnANonEmptyTable_IsRejected()
    {
        var db = Open(NewPath());
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'x')");

        var error = Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("ALTER TABLE t ADD COLUMN c TEXT NOT NULL"));

        Assert.Contains("NOT NULL", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(((IMetadataProvider)db).GetColumns("t"), c => c.Name == "c");
    }

    [Fact]
    public void DropColumn_SurvivesReopenAndItsValueIsGone()
    {
        var path = NewPath();
        var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'keep', 'drop-me')");

        db.ExecuteSQL("ALTER TABLE t DROP COLUMN b");

        Assert.DoesNotContain(((IMetadataProvider)db).GetColumns("t"), c => c.Name == "b");

        Close(db);
        var reopened = Open(path);

        Assert.DoesNotContain(((IMetadataProvider)reopened).GetColumns("t"), c => c.Name == "b");
        var row = reopened.ExecuteQuery("SELECT id, a FROM t").Single();
        Assert.Equal("keep", row["a"]);
        Assert.DoesNotContain("b", row.Keys);
    }

    [Fact]
    public void RenameColumn_SurvivesReopen()
    {
        var path = NewPath();
        var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'value')");

        db.ExecuteSQL("ALTER TABLE t RENAME COLUMN a TO label");

        Assert.Equal("value", db.ExecuteQuery("SELECT label FROM t").Single()["label"]);

        Close(db);
        var reopened = Open(path);

        Assert.Contains(((IMetadataProvider)reopened).GetColumns("t"), c => c.Name == "label");
        Assert.Equal("value", reopened.ExecuteQuery("SELECT label FROM t").Single()["label"]);
        reopened.ExecuteSQL("INSERT INTO t (id, label) VALUES (2, 'second')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM t").Count);
    }

    [Fact]
    public void RenameTable_SurvivesReopenWithItsRows()
    {
        var path = NewPath();
        var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'value')");

        db.ExecuteSQL("ALTER TABLE t RENAME TO renamed");

        Assert.Equal("value", db.ExecuteQuery("SELECT a FROM renamed").Single()["a"]);

        Close(db);
        var reopened = Open(path);

        var tables = ((IMetadataProvider)reopened).GetTables().Select(t => t.Name).ToArray();
        Assert.Contains("renamed", tables);
        Assert.DoesNotContain("t", tables);
        Assert.Equal("value", reopened.ExecuteQuery("SELECT a FROM renamed").Single()["a"]);

        reopened.ExecuteSQL("INSERT INTO renamed (id, a) VALUES (2, 'second')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM renamed").Count);
    }

    [Fact]
    public void AddColumn_OnAFixedWidthTable_SurvivesReopenAndFillsExistingRows()
    {
        // The fixed-width layout is positional: the ALTER must re-serialize every record, not just rename a slot.
        var path = NewPath();
        var db = Open(path, fixedWidth: true);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'x')");

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'added'");

        Close(db);
        var reopened = Open(path, fixedWidth: true);

        Assert.Contains(((IMetadataProvider)reopened).GetColumns("t"), c => c.Name == "b");
        var row = reopened.ExecuteQuery("SELECT id, a, b FROM t").Single();
        Assert.Equal("x", row["a"]);
        Assert.Equal("added", row["b"]);
        Assert.Equal(1, Convert.ToInt32(row["id"], CultureInfo.InvariantCulture));
    }
}
