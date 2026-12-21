// <copyright file="SelectAliasTests.cs" company="MPCoreDeveloper">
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
/// SQLite reads a select-list alias in WHERE when no column of the tables in scope has that name
/// (<c>SELECT a * 2 AS d FROM t WHERE d &gt; 4</c>), and refuses the alias of an aggregate there ("misuse of aggregate").
/// In GROUP BY a name that is both a column and an alias is the column (<c>SELECT UPPER(b) AS b … GROUP BY b</c> groups
/// by b). The engine refused the WHERE alias ("no such column: d"), answered COUNT(*) over a WHERE on its alias, and
/// grouped by the alias. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class SelectAliasTests : IDisposable
{
    private static readonly string[] ThreeRows =
    [
        "CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)",
        "INSERT INTO t VALUES (1, 'x', 10)",
        "INSERT INTO t VALUES (2, 'y', 20)",
        "INSERT INTO t VALUES (3, 'x', 30)",
    ];

    private static readonly string[] FourRows =
    [
        "CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)",
        "INSERT INTO t VALUES (1, 'x', 10)",
        "INSERT INTO t VALUES (2, 'y', 20)",
        "INSERT INTO t VALUES (3, 'x', 30)",
        "INSERT INTO t VALUES (4, 'Y', 30)",
    ];

    private static readonly string[] Joined =
    [
        "CREATE TABLE u(a INTEGER, k INTEGER)",
        "INSERT INTO u VALUES (1, 5)",
        "INSERT INTO u VALUES (3, 7)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SelectAliasTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectAlias_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectAlias_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the query under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. ThreeRows], "SELECT a * 2 AS d FROM t WHERE d > 4", ["6"], null),
        new([.. ThreeRows], "SELECT a * 2 AS d FROM t WHERE d > 2 ORDER BY d", ["4", "6"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k = 2", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k, b FROM t WHERE k >= 2 AND b = 'x'", ["3|x"], null),
        new([.. ThreeRows], "SELECT b AS name FROM t WHERE name = 'x' ORDER BY name", ["x", "x"], null),
        new([.. ThreeRows], "SELECT a + c AS s FROM t WHERE s BETWEEN 15 AND 25", ["22"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k IN (1, 3) ORDER BY k", ["1", "3"], null),
        new([.. ThreeRows], "SELECT UPPER(b) AS u FROM t WHERE u = 'Y'", ["Y"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k IS NOT NULL ORDER BY k", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT b AS v FROM t WHERE v LIKE 'x%' ORDER BY v", ["x", "x"], null),
        new([.. ThreeRows], "SELECT a AS c FROM t WHERE c = 10", ["1"], null),
        new([.. ThreeRows], "SELECT a AS b FROM t WHERE b = 'x' ORDER BY 1", ["1", "3"], null),
        new([.. ThreeRows], "SELECT a * 2 AS d FROM t WHERE d = (SELECT MAX(a) FROM t) - 1", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE NOT k = 1 ORDER BY k", ["2", "3"], null),
        new([.. ThreeRows], "SELECT a * 10 AS d, c FROM t WHERE d = c ORDER BY a", ["10|10", "20|20", "30|30"], null),
        new([.. ThreeRows], "SELECT a AS \"K\" FROM t WHERE K = 2", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE K = 2", ["2"], null),
        new([.. ThreeRows], "SELECT t.a AS k FROM t WHERE k = 3", ["3"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t AS x WHERE k = 3", ["3"], null),
        new([.. ThreeRows], "SELECT COUNT(*) AS n FROM t WHERE n > 0", null, "misuse of aggregate: COUNT()"),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k > 1 ORDER BY k DESC LIMIT 1", ["3"], null),
        new([.. ThreeRows], "SELECT DISTINCT b AS v FROM t WHERE v <> 'y'", ["x"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE zz = 1", null, "no such column: zz"),
        new([.. ThreeRows], "SELECT a AS k, k + 1 AS m FROM t WHERE m = 3", null, "no such column: k"),
        new([.. ThreeRows, "UPDATE t SET c = 0 WHERE a = 1"], "SELECT a AS k, c FROM t WHERE k = 1", ["1|0"], null),
        new([.. ThreeRows], "SELECT a + 1 AS s FROM t WHERE s * 2 = 6", ["3"], null),
        new([.. ThreeRows], "SELECT a + 1 AS s FROM t WHERE -s = -3", ["3"], null),
        new([.. ThreeRows], "SELECT a AS s FROM t WHERE s = 1 OR s = 3 ORDER BY s", ["1", "3"], null),
        new([.. ThreeRows], "SELECT CASE WHEN a > 1 THEN 'big' ELSE 'small' END AS size FROM t WHERE size = 'big' ORDER BY 1", ["big", "big"], null),
        new([.. ThreeRows], "SELECT (SELECT MAX(c) FROM t) AS m, a FROM t WHERE m = 30 AND a = 1", ["30|1"], null),
        new([.. ThreeRows], "SELECT a AS s FROM t WHERE b = 's' ORDER BY a", [], null),
        new([.. ThreeRows], "SELECT a AS s FROM t WHERE 's' = 's' AND s = 2", ["2"], null),
        new([.. ThreeRows], "SELECT a AS \"my k\" FROM t WHERE \"my k\" = 2", ["2"], null),
        new([.. ThreeRows], "SELECT a AS [k] FROM t WHERE k = 2", ["2"], null),
        new([.. ThreeRows], "SELECT a * 2 AS d FROM t WHERE (d > 2) AND (d < 6)", ["4"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE a IN (SELECT a FROM t WHERE c > 10) AND k < 3", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE EXISTS (SELECT 1 FROM t AS z WHERE z.a = k) ORDER BY k", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT a * 2 AS d FROM t WHERE ABS(d) > 4", ["6"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k > 1 AND k < 3 AND k <> 0", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k = 2 GROUP BY k", ["2"], null),
        new([.. ThreeRows, .. Joined], "SELECT t.a AS x, u.k FROM t JOIN u ON u.a = t.a WHERE x > 1", ["3|7"], null),
        new([.. ThreeRows, .. Joined], "SELECT t.c AS k FROM t JOIN u ON u.a = t.a WHERE k > 6 ORDER BY 1", ["30"], null),
        new([.. ThreeRows, .. Joined], "SELECT t.a AS k FROM t, u WHERE u.a = t.a AND k = 3", [], null),
        new([.. ThreeRows, "CREATE VIEW v AS SELECT a, c AS d FROM t"], "SELECT a AS d FROM v WHERE d = 20", ["2"], null),
        new([.. ThreeRows, "CREATE TABLE r(n INTEGER)", "INSERT INTO r SELECT a * 2 AS d FROM t WHERE d > 4"], "SELECT n FROM r", ["6"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k = 1 UNION SELECT a FROM t WHERE a = 3 ORDER BY 1", ["1", "3"], null),
        new([.. ThreeRows], "SELECT SUM(a) AS s FROM t WHERE s > 1", null, "misuse of aggregate: SUM()"),
        new([.. ThreeRows], "SELECT a, ROW_NUMBER() OVER (ORDER BY a) AS rn FROM t WHERE rn = 1", null, "misuse of aliased window function rn"),
        new([.. ThreeRows], "SELECT MAX(a, c) AS m FROM t WHERE m = 20", ["20"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k BETWEEN 2 AND 3 ORDER BY k LIMIT 1", ["2"], null),
        new([.. ThreeRows], "SELECT a AS k FROM t WHERE k IS NULL", [], null),
        new([.. ThreeRows], "SELECT b AS k FROM t WHERE k LIKE '%y%'", ["y"], null),
        new([.. ThreeRows], "SELECT a AS where_ FROM t WHERE where_ = 3", ["3"], null),
        new([.. ThreeRows], "SELECT a AS k, c AS k FROM t WHERE k = 20", [], null),
        new([.. FourRows], "SELECT UPPER(b) AS b, COUNT(*) FROM t GROUP BY b ORDER BY 1, 2", ["X|2", "Y|1", "Y|1"], null),
        new([.. FourRows], "SELECT c / 10 AS a, COUNT(*) FROM t GROUP BY a ORDER BY 1, 2", ["1|1", "2|1", "3|1", "3|1"], null),
        new([.. FourRows], "SELECT a % 2 AS c, SUM(a) FROM t GROUP BY c ORDER BY 1, 2", ["0|2", "1|1", "1|7"], null),
        new([.. FourRows], "SELECT UPPER(b) AS u, COUNT(*) FROM t GROUP BY u ORDER BY u", ["X|2", "Y|2"], null),
        new([.. FourRows], "SELECT a % 2 AS p, SUM(a) FROM t GROUP BY p ORDER BY p", ["0|6", "1|4"], null),
        new([.. FourRows], "SELECT b AS v, COUNT(*) AS n FROM t GROUP BY v HAVING n > 1", ["x|2"], null),
        new([.. FourRows], "SELECT b, COUNT(*) AS n FROM t GROUP BY b HAVING n >= 1 ORDER BY b", ["Y|1", "x|2", "y|1"], null),
        new([.. FourRows], "SELECT b, SUM(c) AS s FROM t GROUP BY b HAVING s > 25 ORDER BY b", ["Y|30", "x|40"], null),
        new([.. FourRows], "SELECT UPPER(b) AS b, COUNT(*) AS n FROM t GROUP BY UPPER(b) ORDER BY b", ["X|2", "Y|2"], null),
        new([.. FourRows], "SELECT c AS a, COUNT(*) FROM t GROUP BY a ORDER BY 1", ["10|1", "20|1", "30|1", "30|1"], null),
        new([.. FourRows], "SELECT a * 0 AS c, COUNT(*) FROM t GROUP BY c ORDER BY 1, 2", ["0|1", "0|1", "0|2"], null),
        new([.. FourRows], "SELECT UPPER(b) AS b FROM t ORDER BY b", ["X", "X", "Y", "Y"], null),
        new([.. FourRows], "SELECT -a AS a FROM t ORDER BY a", ["-4", "-3", "-2", "-1"], null),
        new([.. FourRows], "SELECT a AS k, c FROM t ORDER BY k DESC", ["4|30", "3|30", "2|20", "1|10"], null),
        new([.. FourRows], "SELECT a * 2 AS d FROM t WHERE d > 4 GROUP BY d ORDER BY d", ["6", "8"], null),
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
    public void Script_WithSelectAlias_MatchesSqlite(bool singleFile, int index)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            if (script.Error is not null)
            {
                var error = Assert.ThrowsAny<Exception>(() => Rows(db, script.Statement));
                Assert.Equal(script.Error, error.GetBaseException().Message);
            }
            else
            {
                Assert.Equal(script.Expected!, Rows(db, script.Statement));
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Where_NameOfDerivedTableColumn_ReadsTheColumnNotTheAlias(bool singleFile)
    {
        // A derived table's (or a CTE's) output column of the alias's name is what WHERE reads, as SQLite resolves it:
        // the rewrite reads the source's output names and leaves such a name alone.
        var db = Open(singleFile);
        try
        {
            foreach (var statement in ThreeRows)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(["3"], Rows(db, "SELECT d FROM (SELECT a AS d FROM t) WHERE d = 3"));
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
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
