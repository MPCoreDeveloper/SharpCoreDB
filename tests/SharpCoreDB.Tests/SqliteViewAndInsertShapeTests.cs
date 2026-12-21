// <copyright file="SqliteViewAndInsertShapeTests.cs" company="MPCoreDeveloper">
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
/// Views, qualified stars, ON CONFLICT targets and INSERT value counts against SQLite 3.53's own answers, on both storages.
/// <para>
/// <see cref="NativeScripts"/> run under the default <see cref="SqlDialectKind.Native"/> profile: a view read anywhere in a
/// statement (an aggregate, a join, a subquery, a CTE, a UNION, another view), <c>t.*</c> in a select list, a write to a
/// view, an ON CONFLICT target written in another column order, and a DO UPDATE that changes the conflicting row's key.
/// </para>
/// <para>
/// <see cref="StrictScripts"/> run under the <see cref="SqlDialectKind.Sqlite"/> profile, which also refuses what SQLite
/// refuses and Native reads leniently: a VALUES tuple or SELECT row whose length is not the column count, an empty tuple,
/// and an ON CONFLICT target that is no key of the table.
/// </para>
/// </summary>
public sealed class SqliteViewAndInsertShapeTests : IDisposable
{
    private static readonly string[] TwoTables =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "CREATE TABLE u(a INTEGER, c TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "INSERT INTO t VALUES (2, 'y')",
        "INSERT INTO u VALUES (1, 'p')",
    ];

    private static readonly string[] ThreeRows =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "CREATE TABLE u(a INTEGER, c TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "INSERT INTO t VALUES (2, 'y')",
        "INSERT INTO t VALUES (3, 'x')",
        "INSERT INTO u VALUES (1, 'p')",
        "INSERT INTO u VALUES (3, 'q')",
    ];

    private static readonly string[] StarView = ["CREATE VIEW v AS SELECT * FROM t"];

    private static readonly string[] Keyed = ["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)", "INSERT INTO t VALUES (1, 'x')"];

    private static readonly string[] Plain = ["CREATE TABLE t(a INTEGER, b TEXT)", "INSERT INTO t VALUES (1, 'x')"];

    private static readonly string[] ViewOfT =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "CREATE VIEW v AS SELECT * FROM t",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteViewAndInsertShapeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_ViewShape_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_ViewShape_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the statement under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] NativeScripts =
    [
        new([.. TwoTables], "SELECT * FROM (SELECT t.*, u.c FROM t JOIN u ON t.a = u.a) AS v", ["1|x|p"], null),
        new([.. TwoTables], "SELECT * FROM (SELECT t.* FROM t) AS v", ["1|x", "2|y"], null),
        new([.. TwoTables], "SELECT v.* FROM (SELECT * FROM t) AS v", ["1|x", "2|y"], null),
        new([.. TwoTables], "SELECT v.a FROM (SELECT * FROM t) AS v", ["1", "2"], null),
        new([.. TwoTables], "SELECT count(*) FROM (SELECT * FROM t) AS v", ["2"], null),
        new([.. TwoTables], "SELECT count(*) FROM (SELECT * FROM t)", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT count(*) FROM v", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT max(a), min(b) FROM v", ["2|x"], null),
        new([.. TwoTables, .. StarView], "SELECT b, count(*) FROM v GROUP BY b", ["x|1", "y|1"], null),
        new([.. TwoTables, .. StarView], "SELECT sum(a) FROM v WHERE a > 1", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT v.* FROM v", ["1|x", "2|y"], null),
        new([.. TwoTables, .. StarView], "SELECT v.a, v.b FROM v", ["1|x", "2|y"], null),
        new([.. TwoTables, .. StarView], "SELECT v.* FROM v WHERE v.a = 2", ["2|y"], null),
        new([.. TwoTables, "CREATE VIEW v AS SELECT t.*, u.c FROM t JOIN u ON t.a = u.a"], "SELECT * FROM v", ["1|x|p"], null),
        new([.. TwoTables, "CREATE VIEW v AS SELECT t.* FROM t"], "SELECT * FROM v", ["1|x", "2|y"], null),
        new([.. TwoTables, "CREATE VIEW v AS SELECT t.*, u.c FROM t LEFT JOIN u ON t.a = u.a"], "SELECT a, c FROM v ORDER BY a", ["1|p", "2|NULL"], null),
        new([.. TwoTables, .. StarView], "SELECT * FROM v JOIN u ON v.a = u.a", ["1|x|1|p"], null),
        new([.. TwoTables, .. StarView], "SELECT u.c, v.b FROM u JOIN v ON v.a = u.a", ["p|x"], null),
        new([.. TwoTables, .. StarView], "SELECT count(*) FROM v JOIN u ON v.a = u.a", ["1"], null),
        new([.. TwoTables, .. StarView], "SELECT * FROM v WHERE a IN (SELECT a FROM u)", ["1|x"], null),
        new([.. TwoTables, .. StarView], "SELECT (SELECT count(*) FROM v)", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM v WHERE v.a = t.a)", ["1", "2"], null),
        new([.. TwoTables, .. StarView], "SELECT DISTINCT b FROM v", ["x", "y"], null),
        new([.. TwoTables, .. StarView], "SELECT * FROM v UNION SELECT * FROM t", ["1|x", "2|y"], null),
        new([.. TwoTables, "CREATE VIEW v AS SELECT a, b FROM t", "CREATE VIEW w AS SELECT * FROM v"], "SELECT * FROM w", ["1|x", "2|y"], null),
        new([.. TwoTables, "CREATE VIEW v AS SELECT a, b FROM t", "CREATE VIEW w AS SELECT count(*) AS n FROM v"], "SELECT * FROM w", ["2"], null),
        new([.. TwoTables, .. StarView], "WITH c AS (SELECT * FROM v) SELECT count(*) FROM c", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT avg(a) AS m FROM v", ["1.5"], null),
        new([.. TwoTables, .. StarView], "SELECT count(*) AS n FROM v AS w", ["2"], null),
        new([.. TwoTables, .. StarView], "SELECT w.* FROM v AS w", ["1|x", "2|y"], null),
        new([.. ThreeRows, .. StarView, "CREATE TABLE z AS SELECT * FROM v"], "SELECT * FROM z ORDER BY a", ["1|x", "2|y", "3|x"], null),
        new([.. ThreeRows, .. StarView, "CREATE TABLE z(a INTEGER, b TEXT)", "INSERT INTO z SELECT * FROM v WHERE a > 1"], "SELECT * FROM z ORDER BY a", ["2|y", "3|x"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a FROM t WHERE b = 'x'", "UPDATE u SET c = 'r' WHERE a IN (SELECT a FROM v)"], "SELECT * FROM u ORDER BY a", ["1|r", "3|r"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a FROM t WHERE b = 'x'", "DELETE FROM u WHERE a IN (SELECT a FROM v)"], "SELECT * FROM u", [], null),
        new([.. ThreeRows, .. StarView, "DELETE FROM v WHERE a = 1"], "SELECT count(*) FROM t", null, "cannot modify v because it is a view"),
        new([.. ThreeRows, .. StarView, "INSERT INTO v VALUES (9, 'z')"], "SELECT count(*) FROM t", null, "cannot modify v because it is a view"),
        new([.. ThreeRows, .. StarView, "UPDATE v SET b = 'w'"], "SELECT count(*) FROM t", null, "cannot modify v because it is a view"),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT b, count(*) AS n FROM t GROUP BY b"], "SELECT * FROM v ORDER BY b", ["x|2", "y|1"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT b, count(*) AS n FROM t GROUP BY b"], "SELECT max(n) FROM v", ["2"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a FROM t UNION SELECT a FROM u"], "SELECT count(*) FROM v", ["3"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a FROM t UNION ALL SELECT a FROM u"], "SELECT a FROM v ORDER BY a", ["1", "1", "2", "3", "3"], null),
        new([.. ThreeRows, "CREATE VIEW v AS WITH c AS (SELECT a FROM t WHERE a > 1) SELECT * FROM c"], "SELECT * FROM v ORDER BY a", ["2", "3"], null),
        new([.. ThreeRows, "CREATE VIEW v(k, label) AS SELECT a, b FROM t"], "SELECT label FROM v WHERE k = 2", ["y"], null),
        new([.. ThreeRows, "CREATE VIEW v(k, label) AS SELECT a, b FROM t"], "SELECT count(*) FROM v WHERE label = 'x'", ["2"], null),
        new([.. ThreeRows, "CREATE VIEW v(k, label) AS SELECT a, b FROM t"], "SELECT v.k, u.c FROM v JOIN u ON v.k = u.a ORDER BY v.k", ["1|p", "3|q"], null),
        new([.. ThreeRows, "CREATE VIEW \"my view\" AS SELECT * FROM t"], "SELECT count(*) FROM \"my view\"", ["3"], null),
        new([.. ThreeRows, .. StarView], "WITH v AS (SELECT 42 AS a) SELECT a FROM v", ["42"], null),
        new([.. ThreeRows, "CREATE VIEW v1 AS SELECT * FROM t", "CREATE VIEW v2 AS SELECT a FROM v1 WHERE a > 1", "CREATE VIEW v3 AS SELECT count(*) AS n FROM v2"], "SELECT n FROM v3", ["2"], null),
        new([.. ThreeRows, .. StarView], "SELECT a FROM v WHERE a = (SELECT max(a) FROM v)", ["3"], null),
        new([.. ThreeRows, .. StarView], "SELECT a, (SELECT c FROM u WHERE u.a = v.a) AS c FROM v ORDER BY a", ["1|p", "2|NULL", "3|q"], null),
        new([.. ThreeRows, .. StarView], "SELECT x.a FROM v x JOIN u y ON x.a = y.a ORDER BY x.a", ["1", "3"], null),
        new([.. ThreeRows, .. StarView], "SELECT * FROM t, v WHERE t.a = v.a AND t.a = 2", ["2|y|2|y"], null),
        new([.. ThreeRows, .. StarView], "SELECT count(*) FROM v, u", ["6"], null),
        new([.. ThreeRows, .. StarView], "SELECT a FROM v ORDER BY a DESC LIMIT 1 OFFSET 1", ["2"], null),
        new([.. ThreeRows, .. StarView], "SELECT DISTINCT b FROM v ORDER BY b", ["x", "y"], null),
        new([.. ThreeRows, .. StarView], "SELECT b, group_concat(a) FROM v GROUP BY b ORDER BY b", ["x|1,3", "y|2"], null),
        new([.. ThreeRows, .. StarView], "SELECT * FROM v LEFT JOIN u ON v.a = u.a ORDER BY v.a", ["1|x|1|p", "2|y|NULL|NULL", "3|x|3|q"], null),
        new([.. ThreeRows, .. StarView], "SELECT a FROM v INTERSECT SELECT a FROM u", ["1", "3"], null),
        new([.. ThreeRows, .. StarView], "SELECT a FROM u WHERE a NOT IN (SELECT a FROM v WHERE b = 'y')", ["1", "3"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT * FROM t WHERE a < 3", "DROP VIEW v"], "SELECT count(*) FROM v", null, "no such table: v"),
        new([.. ThreeRows, .. StarView], "SELECT * FROM v WHERE b LIKE 'x%' ORDER BY a", ["1|x", "3|x"], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a * 10 AS d, upper(b) AS ub FROM t"], "SELECT sum(d), min(ub) FROM v", ["60|X"], null),
        new([.. ThreeRows, .. StarView], "SELECT total(a), avg(a), count(b) FROM v WHERE a <> 2", ["4|2|2"], null),
        new([.. ThreeRows, .. StarView], "SELECT b FROM v GROUP BY b HAVING count(*) > 1", ["x"], null),
        new([.. ThreeRows, .. StarView], "SELECT CASE WHEN a > 1 THEN 'big' ELSE 'small' END FROM v ORDER BY a", ["small", "big", "big"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (2, 'x') ON CONFLICT (b) DO UPDATE SET a = 9"], "SELECT * FROM t", ["9|x"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')", "UPDATE t SET a = 9 WHERE b = 'x'"], "SELECT * FROM t", ["9|x"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (2, 'x') ON CONFLICT (b) DO UPDATE SET a = excluded.a"], "SELECT * FROM t", ["2|x"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE, c INTEGER)", "INSERT INTO t VALUES (1, 'x', 0)", "INSERT INTO t VALUES (2, 'x', 5) ON CONFLICT (b) DO UPDATE SET c = excluded.c"], "SELECT * FROM t", ["1|x|5"], null),
        new(["CREATE TABLE t(a TEXT PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES ('k', 'x')", "INSERT INTO t VALUES ('m', 'x') ON CONFLICT (b) DO UPDATE SET a = 'n'"], "SELECT * FROM t", ["n|x"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'y') ON CONFLICT (a) DO UPDATE SET a = 7"], "SELECT * FROM t", ["7|x"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, PRIMARY KEY (a, b))", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'x') ON CONFLICT (b, a) DO NOTHING"], "SELECT * FROM t", ["1|x"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER, PRIMARY KEY (a, b))", "INSERT INTO t VALUES (1, 'x', 0)", "INSERT INTO t VALUES (1, 'x', 4) ON CONFLICT (b, a) DO UPDATE SET c = excluded.c"], "SELECT * FROM t", ["1|x|4"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER, PRIMARY KEY (a, b))", "INSERT INTO t VALUES (1, 'x', 0)", "INSERT INTO t VALUES (1, 'x', 4) ON CONFLICT (a, b) DO UPDATE SET c = excluded.c"], "SELECT * FROM t", ["1|x|4"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c INTEGER, UNIQUE (a, b))", "INSERT INTO t VALUES (1, 'x', 0)", "INSERT INTO t VALUES (1, 'x', 4) ON CONFLICT (b, a) DO UPDATE SET c = excluded.c"], "SELECT * FROM t", ["1|x|4"], null),
    ];

    private static readonly Script[] StrictScripts =
    [
        new([.. ViewOfT], "SELECT * FROM v", ["1|x"], null),
        new([.. ViewOfT], "SELECT a, b FROM v", ["1|x"], null),
        new([.. ViewOfT], "SELECT * FROM v WHERE a = 1", ["1|x"], null),
        new([.. ViewOfT], "SELECT count(*) FROM v", ["1"], null),
        new([.. Plain, "CREATE VIEW v AS SELECT a AS k, b FROM t"], "SELECT * FROM v", ["1|x"], null),
        new([.. Plain, "CREATE VIEW v AS SELECT b, a FROM t"], "SELECT * FROM v", ["x|1"], null),
        new([.. ViewOfT], "SELECT v.* FROM v", ["1|x"], null),
        new([.. Plain, "CREATE VIEW v(p, q) AS SELECT * FROM t"], "SELECT * FROM v", ["1|x"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE TABLE u(a INTEGER, c TEXT)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO u VALUES (1, 'y')", "CREATE VIEW v AS SELECT t.*, u.c FROM t JOIN u ON t.a = u.a"], "SELECT * FROM v", ["1|x|y"], null),
        new([.. ViewOfT], "SELECT * FROM v ORDER BY a DESC LIMIT 1", ["1|x"], null),
        new([.. Plain, "CREATE VIEW v AS SELECT * FROM t WHERE a > 0"], "SELECT * FROM v", ["1|x"], null),
        new([.. Plain, "CREATE VIEW v AS SELECT DISTINCT * FROM t"], "SELECT * FROM v", ["1|x"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t VALUES (1, 'x')"], "SELECT * FROM t", null, "table t has 3 columns but 2 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t VALUES (1, 'x', 2.5, 4)"], "SELECT * FROM t", null, "table t has 3 columns but 4 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t (a, b) VALUES (1)"], "SELECT * FROM t", null, "1 values for 2 columns"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t (a) VALUES (1, 'x')"], "SELECT * FROM t", null, "2 values for 1 columns"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t VALUES (1, 'x', 2.5), (2, 'y')"], "SELECT * FROM t", null, "all VALUES must have the same number of terms"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, c REAL)", "INSERT INTO t VALUES ()"], "SELECT * FROM t", null, "near \")\": syntax error"),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)", "INSERT INTO t VALUES ('x')"], "SELECT * FROM t", null, "table t has 2 columns but 1 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "INSERT INTO t VALUES (1)"], "SELECT * FROM t", null, "table t has 2 columns but 1 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE TABLE s(x INTEGER)", "INSERT INTO s VALUES (1)", "INSERT INTO t SELECT x FROM s"], "SELECT * FROM t", null, "table t has 2 columns but 1 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE TABLE s(x INTEGER, y TEXT, z TEXT)", "INSERT INTO s VALUES (1, 'p', 'q')", "INSERT INTO t SELECT * FROM s"], "SELECT * FROM t", null, "table t has 2 columns but 3 values were supplied"),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE TABLE s(x INTEGER)", "INSERT INTO s VALUES (1)", "INSERT INTO t (a, b) SELECT x FROM s"], "SELECT * FROM t", null, "1 values for 2 columns"),
        new(["CREATE TABLE t(a INTEGER, b TEXT DEFAULT 'd')", "INSERT INTO t DEFAULT VALUES"], "SELECT * FROM t", ["NULL|d"], null),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (b) DO NOTHING"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (a) DO NOTHING"], "SELECT * FROM t", ["1|x"], null),
        new([.. Keyed, "INSERT INTO t VALUES (2, 'y') ON CONFLICT (b) DO NOTHING"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (b) DO UPDATE SET b = 'z'"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (2, 'x') ON CONFLICT (b) DO UPDATE SET a = 9"], "SELECT * FROM t", ["9|x"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'y') ON CONFLICT (b) DO NOTHING"], "SELECT * FROM t", null, "UNIQUE constraint failed: t.a"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, PRIMARY KEY (a, b))", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'x') ON CONFLICT (a) DO NOTHING"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new(["CREATE TABLE t(a INTEGER, b TEXT, PRIMARY KEY (a, b))", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'x') ON CONFLICT (b, a) DO NOTHING"], "SELECT * FROM t", ["1|x"], null),
        new([.. Plain, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (a) DO NOTHING"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE UNIQUE INDEX ix ON t(b)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (2, 'x') ON CONFLICT (b) DO NOTHING"], "SELECT * FROM t", ["1|x"], null),
        new(["CREATE TABLE t(a INTEGER, b TEXT)", "CREATE INDEX ix ON t(b)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (2, 'x') ON CONFLICT (b) DO NOTHING"], "SELECT * FROM t", null, "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint"),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (zz) DO NOTHING"], "SELECT * FROM t", null, "no such column: zz"),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT DO NOTHING"], "SELECT * FROM t", ["1|x"], null),
        new([.. Keyed, "INSERT INTO t VALUES (1, 'y') ON CONFLICT (A) DO UPDATE SET b = excluded.b"], "SELECT * FROM t", ["1|y"], null),
    ];

    public static TheoryData<bool, int> NativeCases() => CasesOf(NativeScripts);

    public static TheoryData<bool, int> StrictCases() => CasesOf(StrictScripts);

    [Theory]
    [MemberData(nameof(NativeCases))]
    public void NativeScript_AgainstSqlite_AnswersAsSqliteDoes(bool singleFile, int index) =>
        Run(NativeScripts[index], Open(singleFile, SqlDialectKind.Native));

    [Theory]
    [MemberData(nameof(StrictCases))]
    public void SqliteProfileScript_AgainstSqlite_AnswersAsSqliteDoes(bool singleFile, int index) =>
        Run(StrictScripts[index], Open(singleFile, SqlDialectKind.Sqlite));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_FewerValuesUnderNative_FillsTheRestWithNull(bool singleFile)
    {
        // Native keeps its extension: SQLite refuses the tuple, the Sqlite profile refuses it too (StrictScripts).
        var db = Open(singleFile, SqlDialectKind.Native);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT, c REAL)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");

            Assert.Equal(["1|x|NULL"], Rows(db, "SELECT * FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_ConflictTargetOnNoKeyUnderNative_FindsNoConflict(bool singleFile)
    {
        var db = Open(singleFile, SqlDialectKind.Native);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'y') ON CONFLICT (a) DO NOTHING");

            Assert.Equal(["1|x", "1|y"], Rows(db, "SELECT * FROM t ORDER BY b"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static TheoryData<bool, int> CasesOf(Script[] scripts)
    {
        var data = new TheoryData<bool, int>();
        foreach (var singleFile in new[] { false, true })
        {
            for (int i = 0; i < scripts.Length; i++)
            {
                data.Add(singleFile, i);
            }
        }

        return data;
    }

    private static void Run(Script script, IDatabase db)
    {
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

    private IDatabase Open(bool singleFile, SqlDialectKind dialect) => _factory.Create(
        singleFile ? _scdbPath : _dirPath,
        "pw",
        config: new DatabaseConfig { SqlDialect = dialect });
}
