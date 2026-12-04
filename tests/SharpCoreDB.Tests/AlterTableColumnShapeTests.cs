// <copyright file="AlterTableColumnShapeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #546 follow-up: <c>ALTER TABLE … ADD/DROP COLUMN</c> changed the in-memory schema but left every stored
/// record in the old, positional fixed-width layout, and the cached layout was not invalidated — so the next read
/// threw <c>IndexOutOfRangeException</c> from <c>FixedWidthCodec.DeserializeRow</c> and the table stayed unreadable
/// until a reopen (the load path rebuilds the layout from metadata, which is why the defect hid). These cases pin
/// that the rows are rewritten with the new column set and stay readable, before and after a reopen.
/// </summary>
public sealed class AlterTableColumnShapeTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_AlterShape546_{Guid.NewGuid():N}");
    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    public AlterTableColumnShapeTests()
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

    [Fact]
    public void AddColumn_OnATableWithRows_KeepsTheExistingRowsReadable()
    {
        var db = OpenWithRow();

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT");

        var row = db.ExecuteQuery("SELECT id, a, b FROM t").Single();
        Assert.Equal(1, Convert.ToInt32(row["id"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("x", row["a"]);
        Assert.Equal(DBNull.Value, row["b"]);
    }

    [Fact]
    public void AddColumn_WithADeclaredDefault_FillsTheExistingRows()
    {
        var db = OpenWithRow();

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'dflt'");

        Assert.Equal("dflt", db.ExecuteQuery("SELECT b FROM t").Single()["b"]);
    }

    [Fact]
    public void DropColumn_OnATableWithRows_KeepsTheSurvivingColumnsReadable()
    {
        var db = OpenWithRow();
        db.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'dflt'");

        db.ExecuteSQL("ALTER TABLE t DROP COLUMN b");

        var row = db.ExecuteQuery("SELECT id, a FROM t").Single();
        Assert.Equal("x", row["a"]);
        Assert.DoesNotContain("b", ((IMetadataProvider)db).GetColumns("t").Select(c => c.Name));
    }

    [Fact]
    public void AddColumn_ThenReopen_KeepsTheRowsAndTheSchema()
    {
        var path = Path.Combine(_root, "reopen");
        var first = _factory.Create(path, "pw");
        first.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        first.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'x')");
        first.ExecuteSQL("ALTER TABLE t ADD COLUMN b TEXT DEFAULT 'dflt'");
        ((IDisposable)first).Dispose();

        var reopened = _factory.Create(path, "pw");
        _opened.Add(reopened);

        var row = reopened.ExecuteQuery("SELECT id, a, b FROM t").Single();
        Assert.Equal("x", row["a"]);
        Assert.Equal("dflt", row["b"]);
        Assert.Contains("b", ((IMetadataProvider)reopened).GetColumns("t").Select(c => c.Name));
    }

    /// <summary>A directory database with one fixed-width table holding one row.</summary>
    private IDatabase OpenWithRow()
    {
        var db = _factory.Create(Path.Combine(_root, $"db_{Guid.NewGuid():N}"), "pw");
        _opened.Add(db);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, a) VALUES (1, 'x')");
        return db;
    }
}
