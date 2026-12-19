// <copyright file="InsertOrReplaceTests.cs" company="MPCoreDeveloper">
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
/// SQLite's INSERT conflict clause: <c>INSERT OR REPLACE INTO …</c> and the <c>REPLACE INTO …</c> alias delete every row
/// the new row conflicts with (the same primary key, or a UNIQUE column held by another row) before they insert it;
/// <c>INSERT OR IGNORE</c> skips a conflicting row; the ABORT/FAIL verbs refuse it. Before, all of these were refused as
/// <c>Unsupported SQL statement: INSERT OR</c> / <c>REPLACE INTO</c>. Every expected table is SQLite 3.53's, on directory
/// and single-file storage.
/// </summary>
public sealed class InsertOrReplaceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public InsertOrReplaceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_InsertOrReplace_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_InsertOrReplace_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_SamePrimaryKey_ReplacesTheRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT OR REPLACE INTO t (id, name) VALUES (1, 'z')");

            Assert.Equal(["1|z", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_ReplaceInto_IsAliasForInsertOrReplace(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("REPLACE INTO t VALUES (2, 'y')");

            Assert.Equal(["1|a", "2|y"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_UniqueConflict_ReplacesTheConflictingRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            // The new row's code 'a' is held by id 1: SQLite deletes that row and inserts (3, 'a').
            db.ExecuteSQL("INSERT OR REPLACE INTO u (id, code) VALUES (3, 'a')");

            Assert.Equal(["2|b", "3|a"], Rows(db, "SELECT id, code FROM u ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_NoConflict_InsertsTheRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT OR REPLACE INTO t VALUES (3, 'c')");

            Assert.Equal(["1|a", "2|b", "3|c"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_MultiRow_ReplacesAndInserts(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT OR REPLACE INTO t VALUES (1, 'x'), (3, 'c'), (2, 'y')");

            Assert.Equal(["1|x", "2|y", "3|c"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_ConflictsWithSeveralRows_RemovesThemAll(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE w (id INTEGER PRIMARY KEY, a TEXT UNIQUE, b TEXT UNIQUE)");
            db.ExecuteSQL("INSERT INTO w VALUES (1, 'a1', 'b1')");
            db.ExecuteSQL("INSERT INTO w VALUES (2, 'a2', 'b2')");
            db.ExecuteSQL("INSERT INTO w VALUES (3, 'a3', 'b3')");

            // (1, 'a2', 'b3') collides with row 1 on the key, with row 2 on a and with row 3 on b: all three go.
            db.ExecuteSQL("INSERT OR REPLACE INTO w VALUES (1, 'a2', 'b3')");

            Assert.Equal(["1|a2|b3"], Rows(db, "SELECT id, a, b FROM w ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplaceSelect_ReplacesConflictingRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE s (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO s VALUES (1, 'q')");
            db.ExecuteSQL("INSERT INTO s VALUES (9, 'r')");

            db.ExecuteSQL("INSERT OR REPLACE INTO t (id, name) SELECT id, name FROM s");

            Assert.Equal(["1|q", "2|b", "9|r"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrIgnore_SkipsConflictingRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT OR IGNORE INTO t VALUES (1, 'ignored')");
            Assert.Equal(["1|a", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));

            db.ExecuteSQL("INSERT OR IGNORE INTO t VALUES (1, 'ignored'), (5, 'new')");
            Assert.Equal(["1|a", "2|b", "5|new"], Rows(db, "SELECT id, name FROM t ORDER BY id"));

            // The UNIQUE column: code 'a' is taken by id 1, 'd' is free.
            db.ExecuteSQL("INSERT OR IGNORE INTO u (id, code) VALUES (4, 'a')");
            db.ExecuteSQL("INSERT OR IGNORE INTO u (id, code) VALUES (4, 'd')");
            Assert.Equal(["1|a", "2|b", "4|d"], Rows(db, "SELECT id, code FROM u ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_InsertOrReplaceReturning_ReturnsTheInsertedRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var replaced = db.ExecuteQuery("INSERT OR REPLACE INTO t (id, name) VALUES (1, 'r') RETURNING id, name");
            Assert.Equal(["1|r"], replaced.Select(static r => string.Join("|", r.Values.Select(Text))));

            // An ignored row was not inserted, so RETURNING returns nothing (SQLite).
            var ignored = db.ExecuteQuery("INSERT OR IGNORE INTO t (id, name) VALUES (1, 'x') RETURNING id, name");
            Assert.Empty(ignored);

            Assert.Equal(["1|r", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplaceWithParameter_IsBound(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL(
                "INSERT OR REPLACE INTO t (id, name) VALUES (@id, @name)",
                new Dictionary<string, object?> { ["@id"] = 1, ["@name"] = "p" });

            Assert.Equal(["1|p", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_WithBeforeInsertOrReplace_ReplacesTheConflictingRow(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("WITH c(id, name) AS (SELECT 1, 'w') INSERT OR REPLACE INTO t (id, name) SELECT id, name FROM c");

            Assert.Equal(["1|w", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrAbortOnConflict_RefusesTheRowAndChangesNothing(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT OR ABORT INTO t VALUES (1, 'x')"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT OR FAIL INTO t VALUES (1, 'x')"));

            Assert.Equal(["1|a", "2|b"], Rows(db, "SELECT id, name FROM t ORDER BY id"));

            // A row without a conflict inserts under these verbs too.
            db.ExecuteSQL("INSERT OR ABORT INTO t VALUES (3, 'c')");
            Assert.Equal(["1|a", "2|b", "3|c"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_InsertOrReplace_OnAPkLessTable_InsertsAsUsual(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE p (a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO p VALUES (1, 'x')");

            // No primary key and no UNIQUE column: nothing conflicts, so the row is a plain insert (SQLite rowid table).
            db.ExecuteSQL("INSERT OR REPLACE INTO p VALUES (1, 'y')");

            Assert.Equal(["1|x", "1|y"], Rows(db, "SELECT a, b FROM p"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSql_InsertOrReplaceStatements_ApplyReplaceSemantics(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteBatchSQL([
                "INSERT OR REPLACE INTO t (id, name) VALUES (1, 'batch1')",
                "INSERT OR REPLACE INTO t (id, name) VALUES (2, 'batch2')",
                "REPLACE INTO t (id, name) VALUES (3, 'batch3')",
            ]);

            Assert.Equal(["1|batch1", "2|batch2", "3|batch3"], Rows(db, "SELECT id, name FROM t ORDER BY id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        db.ExecuteSQL("CREATE TABLE u (id INTEGER PRIMARY KEY, code TEXT UNIQUE)");
        db.ExecuteSQL("INSERT INTO u VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO u VALUES (2, 'b')");
        return db;
    }
}
