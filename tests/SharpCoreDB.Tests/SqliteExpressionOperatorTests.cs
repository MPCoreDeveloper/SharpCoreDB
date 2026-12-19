// <copyright file="SqliteExpressionOperatorTests.cs" company="MPCoreDeveloper">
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
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// The expression operators the SQLite audit (#788) found answered as their own source text: bitwise
/// <c>&amp; | ~ &lt;&lt; &gt;&gt;</c>, a <c>COLLATE NOCASE</c> on a comparison, and <c>IS [NOT] TRUE | FALSE | UNKNOWN</c>
/// (the directory storage read <c>flag IS TRUE</c> as <c>IS NOT NULL</c>). Also <c>LOCALTIME</c>/<c>LOCALTIMESTAMP</c>
/// and SQLite's <c>concat_ws</c>. Every expected result is SQLite 3.49's (or the standard's for <c>IS UNKNOWN</c>,
/// which SQLite spells with <c>IS NULL</c>). Run on directory and single-file storage.
/// </summary>
public sealed class SqliteExpressionOperatorTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteExpressionOperatorTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Operators_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Operators_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE flags (id INTEGER PRIMARY KEY, flag INTEGER)",
        "INSERT INTO flags VALUES (1, 1)",
        "INSERT INTO flags VALUES (2, 0)",
        "INSERT INTO flags VALUES (3, NULL)",
        "INSERT INTO flags VALUES (4, 2)",
        "INSERT INTO flags VALUES (5, -1)",
        "CREATE TABLE names (id INTEGER PRIMARY KEY, name TEXT)",
        "INSERT INTO names VALUES (1, 'Alice')",
        "INSERT INTO names VALUES (2, 'bob')",
        "INSERT INTO names VALUES (3, 'ALICE')",
    ];

    private static string Rows(IEnumerable<Dictionary<string, object>> rows)
        => string.Join(";", rows.Select(r => string.Join("|", r.Values.Select(Val))));

    private static string Val(object? value) => value switch
    {
        null or DBNull => "NULL",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private void OnBoth(Action<IDatabase> action)
    {
        IDatabase? dir = null;
        IDatabase? scdb = null;
        try
        {
            dir = _factory.Create(_dirPath, "pw");
            scdb = _factory.Create(_scdbPath, "pw");
            foreach (var stmt in Fixture)
            {
                dir.ExecuteSQL(stmt);
                scdb.ExecuteSQL(stmt);
            }

            action(dir);
            action(scdb);
        }
        finally
        {
            (dir as IDisposable)?.Dispose();
            (scdb as IDisposable)?.Dispose();
        }
    }

    private void AssertQueries(IDatabase db, params (string Sql, string Expected)[] cases)
    {
        foreach (var (sql, expected) in cases)
        {
            string actual;
            try
            {
                actual = Rows(db.ExecuteQuery(sql));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Query failed: {sql}", ex);
            }

            Assert.True(expected == actual, $"{sql} → expected [{expected}], got [{actual}]");
        }
    }

    [Fact]
    public void BitwiseOperators_MatchSqlite()
    {
        OnBoth(db => AssertQueries(db,
            ("SELECT 5 & 3 AS a, 5 | 2 AS b, ~5 AS c, 1 << 3 AS d, 16 >> 2 AS e", "1|7|-6|8|4"),
            ("SELECT 1 + 2 << 2 AS a, 2 & 3 = 2 AS b, 1 << 2 + 1 AS c, 10 - 3 & 1 AS d, 1 | 2 & 1 AS e", "12|1|8|1|1"),
            ("SELECT 5.9 & 3 AS a, ~2.5 AS b", "1|-3"),
            ("SELECT 1 << 64 AS a, 1 >> 64 AS b, -1 >> 64 AS c, -8 >> 1 AS d, 8 >> -1 AS e, 8 << -1 AS f", "0|0|-1|-4|16|4"),
            ("SELECT NULL & 1 AS a, ~NULL AS b", "NULL|NULL"),
            ("SELECT id, flag & 1 AS odd FROM flags ORDER BY id", "1|1;2|0;3|NULL;4|0;5|1"),
            ("SELECT id, ~flag AS inv FROM flags WHERE id <= 2 ORDER BY id", "1|-2;2|-1"),
            ("SELECT id FROM flags WHERE (flag & 1) = 1 ORDER BY id", "1;5"),
            ("SELECT id FROM flags WHERE flag & 1 = 1 ORDER BY id", "1;5")));
    }

    [Fact]
    public void CollateNoCase_Comparisons_MatchSqlite()
    {
        OnBoth(db => AssertQueries(db,
            ("SELECT ('a' = 'A' COLLATE NOCASE) AS a, ('a' = 'A') AS b, ('a' < 'B' COLLATE NOCASE) AS c, ('a' COLLATE NOCASE = 'A') AS d", "1|0|1|1"),
            ("SELECT (10 = 10.9 COLLATE NOCASE) AS a, ('abc' = 'ABC' COLLATE BINARY) AS b", "0|0"),
            ("SELECT id FROM names WHERE name = 'alice' COLLATE NOCASE ORDER BY id", "1;3"),
            ("SELECT id FROM names WHERE name COLLATE NOCASE = 'alice' ORDER BY id", "1;3"),
            ("SELECT id FROM names WHERE name = 'alice' ORDER BY id", ""),
            ("SELECT id, name = 'ALICE' COLLATE NOCASE AS eq FROM names ORDER BY id", "1|1;2|0;3|1")));
    }

    [Fact]
    public void IsTruthPredicates_MatchSqliteAndStandard()
    {
        OnBoth(db => AssertQueries(db,
            ("SELECT 0 IS FALSE AS a, 1 IS TRUE AS b, 2 IS TRUE AS c, 0 IS NOT FALSE AS d, NULL IS TRUE AS e, NULL IS NOT TRUE AS f", "1|1|1|0|0|1"),
            ("SELECT NULL IS UNKNOWN AS a, NULL IS NOT UNKNOWN AS b, 0 IS UNKNOWN AS c, 1 IS NOT UNKNOWN AS d", "1|0|0|1"),
            ("SELECT '1' IS TRUE AS a, 'x' IS TRUE AS b, '' IS FALSE AS c", "1|0|1"),
            ("SELECT id FROM flags WHERE flag IS TRUE ORDER BY id", "1;4;5"),
            ("SELECT id FROM flags WHERE flag IS FALSE ORDER BY id", "2"),
            ("SELECT id FROM flags WHERE flag IS NOT TRUE ORDER BY id", "2;3"),
            ("SELECT id FROM flags WHERE flag IS UNKNOWN ORDER BY id", "3"),
            ("SELECT id FROM flags WHERE flag IS NOT UNKNOWN ORDER BY id", "1;2;4;5"),
            ("SELECT id, flag IS TRUE AS t, flag IS FALSE AS f FROM flags ORDER BY id", "1|1|0;2|0|1;3|0|0;4|1|0;5|1|0")));
    }

    [Fact]
    public void LocalTimeKeywords_And_ConcatWs_MatchSqlite()
    {
        var stamp = new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$");
        var clock = new Regex(@"^\d{2}:\d{2}:\d{2}$");

        OnBoth(db =>
        {
            Assert.Matches(stamp, Val(db.ExecuteQuery("SELECT LOCALTIMESTAMP AS v")[0]["v"]));
            Assert.Matches(clock, Val(db.ExecuteQuery("SELECT LOCALTIME AS v")[0]["v"]));
            var combined = Val(db.ExecuteQuery("SELECT LOCALTIMESTAMP AS ts FROM flags WHERE id = 1")[0]["ts"]);
            Assert.Matches(stamp, combined);

            AssertQueries(db,
                ("SELECT concat_ws('-', 'a', NULL, 'b') AS a, concat_ws('-', '', 'x') AS b, concat_ws(NULL, 'a') AS c, concat_ws('-', 'a', '', 'b') AS d, concat_ws('-', '', '') AS e", "a-b|x|NULL|a-b|"),
                ("SELECT concat_ws(',', name, 'x') AS v FROM names WHERE id = 1", "Alice,x"));
        });
    }
}
