// <copyright file="AlterTableLegacyLayoutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>ALTER TABLE … ADD/DROP COLUMN</c> on a directory-storage table that keeps the legacy variable-length record codec
/// (a table without a declared PRIMARY KEY — the fixed-width layout is the default only for keyed tables). The legacy
/// codec is positional like the fixed-width one, and the old records used to be left behind, so the next SELECT failed
/// with "Data truncated during deserialization" and the next INSERT with a KeyNotFoundException. The rows are now
/// rewritten under the new column set, on both codecs, and stay readable before and after a reopen.
/// </summary>
public sealed class AlterTableLegacyLayoutTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_AlterLegacy_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public AlterTableLegacyLayoutTests()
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
    public void AddColumn_OnLegacyTableWithRows_KeepsRowsReadableAndInsertsUpdateDeleteWork()
    {
        var db = OpenLegacyWithRows();

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN extra TEXT");

        Assert.Equal(["1|a|NULL", "2|b|NULL"], Rows(db, "SELECT id, name, extra FROM t ORDER BY id"));

        db.ExecuteSQL("INSERT INTO t (id, name, extra) VALUES (3, 'c', 'x')");
        db.ExecuteSQL("UPDATE t SET extra = 'u' WHERE id = 1");
        Assert.Equal(["1|a|u", "2|b|NULL", "3|c|x"], Rows(db, "SELECT id, name, extra FROM t ORDER BY id"));

        db.ExecuteSQL("DELETE FROM t WHERE id = 2");
        Assert.Equal(["1|a|u", "3|c|x"], Rows(db, "SELECT id, name, extra FROM t ORDER BY id"));
    }

    [Fact]
    public void AddColumn_WithDeclaredDefault_OnLegacyTable_FillsTheExistingRows()
    {
        var db = OpenLegacyWithRows();

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN extra TEXT DEFAULT 'dflt'");

        Assert.Equal(["1|a|dflt", "2|b|dflt"], Rows(db, "SELECT id, name, extra FROM t ORDER BY id"));
    }

    [Fact]
    public void DropColumn_OnLegacyTable_KeepsTheSurvivingColumnsReadable()
    {
        var db = OpenLegacy("CREATE TABLE t (id INTEGER, name TEXT, note TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a', 'n1')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b', 'n2')");

        db.ExecuteSQL("ALTER TABLE t DROP COLUMN note");

        Assert.Equal(["1|a", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        Assert.DoesNotContain("note", ((IMetadataProvider)db).GetColumns("t").Select(c => c.Name));

        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (3, 'c')");
        Assert.Equal(["1|a", "2|b", "3|c"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
    }

    [Fact]
    public void AddColumn_OnLegacyTable_ThenReopen_KeepsTheRowsAndSchema()
    {
        var path = Path.Combine(_root, "reopen");
        var first = _factory.Create(path, "pw");
        first.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        first.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        first.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        first.ExecuteSQL("ALTER TABLE t ADD COLUMN extra TEXT DEFAULT 'dflt'");
        ((IDisposable)first).Dispose();

        var reopened = _factory.Create(path, "pw");
        _opened.Add(reopened);

        Assert.Equal(["1|a|dflt", "2|b|dflt"], Rows(reopened, "SELECT id, name, extra FROM t ORDER BY id"));
        Assert.Contains("extra", ((IMetadataProvider)reopened).GetColumns("t").Select(c => c.Name));
        reopened.ExecuteSQL("INSERT INTO t (id, name, extra) VALUES (3, 'c', 'x')");
        Assert.Equal(["1|a|dflt", "2|b|dflt", "3|c|x"], Rows(reopened, "SELECT id, name, extra FROM t ORDER BY id"));
    }

    [Fact]
    public void AddColumn_TwiceWithRowsInBetween_KeepsEveryRowReadable()
    {
        var db = OpenLegacyWithRows();
        db.ExecuteSQL("ALTER TABLE t ADD COLUMN extra TEXT");
        db.ExecuteSQL("INSERT INTO t (id, name, extra) VALUES (3, 'c', 'x')");

        db.ExecuteSQL("ALTER TABLE t ADD COLUMN score INTEGER DEFAULT 7");

        Assert.Equal(
            ["1|a|NULL|7", "2|b|NULL|7", "3|c|x|7"],
            Rows(db, "SELECT id, name, extra, score FROM t ORDER BY id"));
    }

    [Fact]
    public void AddColumn_NotNullWithoutDefault_OnNonEmptyLegacyTable_IsRefused()
    {
        var db = OpenLegacyWithRows();

        var error = Assert.ThrowsAny<InvalidOperationException>(
            () => db.ExecuteSQL("ALTER TABLE t ADD COLUMN c TEXT NOT NULL"));

        Assert.Contains("NOT NULL", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("c", ((IMetadataProvider)db).GetColumns("t").Select(col => col.Name));
        Assert.Equal(["1|a", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    /// <summary>A directory database with a legacy (PK-less) table holding two rows.</summary>
    private IDatabase OpenLegacyWithRows() => OpenLegacy("CREATE TABLE t (id INTEGER, name TEXT)", withRows: true);

    private IDatabase OpenLegacy(string createSql, bool withRows = false)
    {
        var db = _factory.Create(Path.Combine(_root, $"db_{Guid.NewGuid():N}"), "pw");
        _opened.Add(db);
        db.ExecuteSQL(createSql);
        if (withRows)
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        }

        return db;
    }
}
