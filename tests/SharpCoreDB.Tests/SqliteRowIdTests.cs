// <copyright file="SqliteRowIdTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Constants;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// SQLite's rowid (also <c>oid</c> and <c>_rowid_</c>) of a table created without a PRIMARY KEY under
/// <see cref="SqliteRowIdMode.VirtualInteger"/>, on both storages, each expected result SQLite 3.53's own. Such a table
/// keeps the rowid in the hidden column <see cref="PersistenceConstants.VirtualRowIdColumnName"/>: new rows take the next
/// value, a row may set its own, a value in use is refused, and <c>SELECT *</c>, <c>RETURNING *</c> and an INSERT
/// without a column list leave it out.
/// </summary>
public sealed class SqliteRowIdTests : IDisposable
{
    private static readonly string[] Three =
    [
        "CREATE TABLE t(a TEXT, b INTEGER)",
        "INSERT INTO t VALUES ('x', 10)",
        "INSERT INTO t VALUES ('y', 20)",
        "INSERT INTO t VALUES ('z', 30)",
    ];

    private static readonly string[] Small =
    [
        "CREATE TABLE t(a TEXT, b INTEGER)",
        "INSERT INTO t VALUES ('x', 1)",
        "INSERT INTO t VALUES ('y', 2)",
        "INSERT INTO t VALUES ('z', 3)",
    ];

    private static readonly string[] Two =
    [
        "CREATE TABLE t(a TEXT, b INTEGER)",
        "INSERT INTO t VALUES ('x', 10)",
        "INSERT INTO t VALUES ('y', 20)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteRowIdTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowId_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowId_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the statement under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. Three], "SELECT rowid, a FROM t", ["1|x", "2|y", "3|z"], null),
        new([.. Three], "SELECT oid, _rowid_, b FROM t", ["1|1|10", "2|2|20", "3|3|30"], null),
        new([.. Three], "SELECT * FROM t", ["x|10", "y|20", "z|30"], null),
        new([.. Three], "SELECT t.rowid FROM t WHERE a = 'y'", ["2"], null),
        new([.. Three], "SELECT a FROM t WHERE rowid = 2", ["y"], null),
        new([.. Three], "SELECT a FROM t WHERE rowid > 1 ORDER BY rowid DESC", ["z", "y"], null),
        new([.. Three], "SELECT x.rowid, x.a FROM t x WHERE x.rowid IN (1, 3)", ["1|x", "3|z"], null),
        new([.. Three], "SELECT count(*) FROM t WHERE rowid BETWEEN 2 AND 3", ["2"], null),
        new([.. Three], "SELECT max(rowid) FROM t", ["3"], null),
        new([.. Three, "DELETE FROM t WHERE rowid = 2"], "SELECT rowid, a FROM t", ["1|x", "3|z"], null),
        new([.. Three, "UPDATE t SET b = 99 WHERE rowid = 3"], "SELECT rowid, b FROM t", ["1|10", "2|20", "3|99"], null),
        new([.. Three, "DELETE FROM t WHERE rowid = 1", "INSERT INTO t VALUES ('w', 40)"], "SELECT rowid, a FROM t", ["2|y", "3|z", "4|w"], null),
        new([.. Three, "INSERT INTO t (rowid, a, b) VALUES (10, 'p', 1)"], "SELECT rowid, a FROM t", ["1|x", "2|y", "3|z", "10|p"], null),
        new([.. Three, "INSERT INTO t (rowid, a, b) VALUES (10, 'p', 1)", "INSERT INTO t VALUES ('q', 2)"], "SELECT rowid, a FROM t", ["1|x", "2|y", "3|z", "10|p", "11|q"], null),
        new([.. Three, "INSERT INTO t (rowid, a, b) VALUES (2, 'p', 1)"], "SELECT rowid, a FROM t", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Three, "UPDATE t SET rowid = 7 WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", ["2|y", "3|z", "7|x"], null),
        new([.. Three, "UPDATE t SET rowid = 2 WHERE a = 'x'"], "SELECT rowid, a FROM t", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Three, "INSERT INTO t VALUES ('n', 5)"], "SELECT last_insert_rowid()", ["4"], null),
        new([.. Three, "INSERT INTO t (a, b) VALUES ('n', 5)"], "SELECT rowid FROM t WHERE a = 'n'", ["4"], null),
        new([.. Three], "SELECT a FROM t ORDER BY rowid DESC LIMIT 1", ["z"], null),
        new([.. Three], "SELECT rowid AS r, a FROM t WHERE r = 2", ["2|y"], null),
        new([.. Three], "SELECT a, rowid FROM t WHERE b >= 20", ["y|2", "z|3"], null),
        new([.. Three], "SELECT (SELECT max(rowid) FROM t) AS m", ["3"], null),
        new([.. Three], "SELECT a FROM t WHERE rowid = (SELECT max(rowid) FROM t)", ["z"], null),
        new([.. Three, "CREATE TABLE u(k INTEGER PRIMARY KEY, v TEXT)", "INSERT INTO u VALUES (1, 'one')"], "SELECT t.rowid, u.v FROM t JOIN u ON u.k = t.rowid", ["1|one"], null),
        new([.. Three], "SELECT rowid, a FROM t WHERE a <> 'y' ORDER BY rowid", ["1|x", "3|z"], null),
        new([.. Three, "INSERT INTO t SELECT a, b FROM t"], "SELECT rowid, a FROM t", ["1|x", "2|y", "3|z", "4|x", "5|y", "6|z"], null),
        new([.. Three], "SELECT typeof(rowid) FROM t WHERE a = 'x'", ["integer"], null),
        new([.. Small, "UPDATE t SET rowid = rowid + 1"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "UPDATE t SET rowid = rowid + 10"], "SELECT rowid, a FROM t ORDER BY rowid", ["11|x", "12|y", "13|z"], null),
        new([.. Small, "UPDATE t SET rowid = NULL WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "datatype mismatch"),
        new([.. Small, "UPDATE t SET rowid = 'abc' WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "datatype mismatch"),
        new([.. Small, "UPDATE t SET rowid = '7' WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", ["2|y", "3|z", "7|x"], null),
        new([.. Small, "UPDATE t SET rowid = 2.0 WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "UPDATE t SET rowid = 2.5 WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "datatype mismatch"),
        new([.. Small, "UPDATE t SET rowid = 3 - rowid WHERE a <> 'y'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES ('abc', 'p')"], "SELECT rowid, a FROM t ORDER BY rowid", null, "datatype mismatch"),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES (2.5, 'p')"], "SELECT rowid, a FROM t ORDER BY rowid", null, "datatype mismatch"),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES ('8', 'p')"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x", "2|y", "3|z", "8|p"], null),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES (NULL, 'p')"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x", "2|y", "3|z", "4|p"], null),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES (5, 'p'), (5, 'q')"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "INSERT INTO t (rowid, a) VALUES (2, 'p')"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "INSERT INTO t (rowid, a) SELECT rowid + 100, a FROM t"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x", "2|y", "3|z", "101|x", "102|y", "103|z"], null),
        new([.. Small, "INSERT INTO t (rowid, a) SELECT rowid, a FROM t"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "UPDATE t SET rowid = 2 WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", null, "UNIQUE constraint failed: t.rowid"),
        new([.. Small, "UPDATE t SET rowid = 7 WHERE a = 'x'"], "SELECT rowid, a FROM t ORDER BY rowid", ["2|y", "3|z", "7|x"], null),
        new([.. Two, "ALTER TABLE t ADD COLUMN c TEXT", "INSERT INTO t VALUES ('z', 30, 'cc')"], "SELECT rowid, * FROM t", ["1|x|10|NULL", "2|y|20|NULL", "3|z|30|cc"], null),
        new([.. Two, "ALTER TABLE t ADD COLUMN c TEXT DEFAULT 'd'"], "SELECT * FROM t WHERE rowid = 2", ["y|20|d"], null),
        new([.. Two, "ALTER TABLE t RENAME COLUMN b TO bb"], "SELECT rowid, bb FROM t", ["1|10", "2|20"], null),
        new([.. Two, "ALTER TABLE t DROP COLUMN b"], "SELECT rowid, * FROM t", ["1|x", "2|y"], null),
        new([.. Two, "ALTER TABLE t RENAME TO t2"], "SELECT rowid, a FROM t2", ["1|x", "2|y"], null),
        new([.. Two], "INSERT INTO t VALUES ('z', 30) RETURNING *", ["z|30"], null),
        new([.. Two], "INSERT INTO t VALUES ('z', 30) RETURNING rowid, a", ["3|z"], null),
        new([.. Two], "DELETE FROM t WHERE a = 'x' RETURNING *", ["x|10"], null),
        new([.. Two], "UPDATE t SET b = 1 WHERE rowid = 2 RETURNING rowid, b", ["2|1"], null),
        new([.. Two, "CREATE VIEW v AS SELECT rowid AS r, a FROM t"], "SELECT * FROM v", ["1|x", "2|y"], null),
        new([.. Two], "WITH c AS (SELECT rowid AS r, a FROM t) SELECT r, a FROM c WHERE r > 1", ["2|y"], null),
        new([.. Two], "WITH c AS (SELECT * FROM t) SELECT * FROM c", ["x|10", "y|20"], null),
        new([.. Two, "CREATE TABLE u AS SELECT * FROM t"], "SELECT rowid, * FROM u", ["1|x|10", "2|y|20"], null),
        new([.. Two, "CREATE TABLE u(a TEXT, b INTEGER)", "INSERT INTO u SELECT * FROM t"], "SELECT rowid, * FROM u", ["1|x|10", "2|y|20"], null),
        new([.. Two, "CREATE TABLE u(a TEXT, c INTEGER)", "INSERT INTO u VALUES ('x', 5)"], "SELECT * FROM t NATURAL JOIN u", ["x|10|5"], null),
        new([.. Two, "CREATE TABLE u(a TEXT, c INTEGER)", "INSERT INTO u VALUES ('x', 5)"], "SELECT * FROM t JOIN u USING (a)", ["x|10|5"], null),
        new([.. Two, "CREATE TABLE u(a TEXT, c INTEGER)", "INSERT INTO u VALUES ('x', 5)"], "SELECT * FROM t JOIN u ON t.a = u.a", ["x|10|x|5"], null),
        new([.. Two, "CREATE TABLE u(a TEXT, c INTEGER)", "INSERT INTO u VALUES ('x', 5)"], "SELECT t.rowid, u.rowid, t.a FROM t JOIN u ON t.a = u.a", ["1|1|x"], null),
        new([.. Two], "SELECT count(*) FROM t", ["2"], null),
        new([.. Two], "SELECT DISTINCT b FROM t ORDER BY b", ["10", "20"], null),
        new([.. Two], "SELECT b, count(*) FROM t GROUP BY b ORDER BY b", ["10|1", "20|1"], null),
        new([.. Two], "SELECT * FROM t WHERE a = 'y'", ["y|20"], null),
        new([.. Two], "SELECT * FROM t ORDER BY rowid DESC", ["y|20", "x|10"], null),
        new([.. Two], "SELECT * FROM t WHERE rowid IN (SELECT rowid FROM t WHERE b > 10)", ["y|20"], null),
        new([.. Two], "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM t AS t2 WHERE t2.rowid = t.rowid + 1)", ["x"], null),
        new([.. Two, "INSERT OR REPLACE INTO t (rowid, a, b) VALUES (1, 'q', 0)"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|q", "2|y"], null),
        new([.. Two, "INSERT OR IGNORE INTO t (rowid, a, b) VALUES (1, 'q', 0)"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x", "2|y"], null),
        new([.. Two, "INSERT INTO t (rowid, a, b) VALUES (1, 'q', 0) ON CONFLICT (rowid) DO UPDATE SET a = excluded.a"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|q", "2|y"], null),
        new([.. Two], "SELECT rowid + 1, rowid * 2 FROM t", ["2|2", "3|4"], null),
        new([.. Two], "SELECT rowid AS id FROM t ORDER BY id DESC", ["2", "1"], null),
        new([.. Two], "SELECT * FROM t LIMIT 1 OFFSET 1", ["y|20"], null),
        new([.. Two], "SELECT a FROM t WHERE _rowid_ = 1", ["x"], null),
        new([.. Two, "INSERT INTO t (rowid, a, b) VALUES (1, 'q', 0) ON CONFLICT DO NOTHING"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x", "2|y"], null),
        new([.. Two, "INSERT INTO t (rowid, a, b) VALUES (2, 'q', 0) ON CONFLICT (rowid) DO UPDATE SET b = t.b + excluded.b + 1 WHERE excluded.a = 'q'"], "SELECT rowid, a, b FROM t ORDER BY rowid", ["1|x|10", "2|y|21"], null),
        new([.. Two, "INSERT INTO t (rowid, a, b) VALUES (2, 'q', 0) ON CONFLICT (rowid) DO UPDATE SET b = 5 WHERE excluded.a = 'zz'"], "SELECT rowid, a, b FROM t ORDER BY rowid", ["1|x|10", "2|y|20"], null),
        new([.. Two, "INSERT OR REPLACE INTO t (rowid, a, b) VALUES (2, 'q', 0), (5, 'r', 1)"], "SELECT rowid, a, b FROM t ORDER BY rowid", ["1|x|10", "2|q|0", "5|r|1"], null),
        new([.. Two], "INSERT INTO t (rowid, a, b) VALUES (1, 'q', 0) ON CONFLICT (rowid) DO UPDATE SET a = excluded.a RETURNING rowid, a", ["1|q"], null),
        new([.. Two, "INSERT OR REPLACE INTO t (rowid, a, b) SELECT rowid, a || '!', b FROM t"], "SELECT rowid, a FROM t ORDER BY rowid", ["1|x!", "2|y!"], null),
    ];

    public static TheoryData<bool, int> Cases()
    {
        var data = new TheoryData<bool, int>();
        foreach (var singleFile in new[] { false, true })
        {
            for (int i = 0; i < Scripts.Length; i++)
            {
                data.Add(singleFile, i);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Script_AgainstSqlite_AnswersAsSqliteDoes(bool singleFile, int index)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            if (script.Error is not null)
            {
                // SQLite stops at the first statement that fails, a setup statement included.
                var error = Assert.ThrowsAny<Exception>(() =>
                {
                    foreach (var statement in script.Statements)
                    {
                        db.ExecuteSQL(statement);
                    }

                    Rows(db, script.Statement);
                });
                Assert.Equal(script.Error, error.GetBaseException().Message);
                return;
            }

            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(script.Expected!, Rows(db, script.Statement));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RowId_AfterReopen_IsKeptAndContinues(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a TEXT, b INTEGER)");
            db.ExecuteSQL("INSERT INTO t VALUES ('x', 1)");
            db.ExecuteSQL("INSERT INTO t (rowid, a, b) VALUES (10, 'y', 2)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            // The stored rowids are read back, and the next one continues after the highest.
            db.ExecuteSQL("INSERT INTO t VALUES ('z', 3)");

            Assert.Equal(["1|x", "10|y", "11|z"], Rows(db, "SELECT rowid, a FROM t ORDER BY rowid"));
            Assert.Equal(["x|1", "y|2", "z|3"], Rows(db, "SELECT * FROM t ORDER BY a"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetColumns_TableWithoutPrimaryKey_HidesTheRowIdColumn(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a TEXT, b INTEGER)");

            var columns = ((IMetadataProvider)db).GetColumns("t");

            Assert.Equal(["a", "b"], columns.Select(static c => c.Name));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte[] => "BLOB",
        double d when d == Math.Floor(d) && Math.Abs(d) < 9e18 => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(
        singleFile ? _scdbPath : _dirPath,
        "pw",
        config: new DatabaseConfig { SqliteRowIdMode = SqliteRowIdMode.VirtualInteger });
}
