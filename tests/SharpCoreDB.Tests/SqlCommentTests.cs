// <copyright file="SqlCommentTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// SQLite reads a comment as whitespace: <c>-- …</c> to the end of its line, <c>/* … */</c> to its closer. The
/// statement readers did not know about comments, so a trailing <c>-- note</c> became part of the WHERE clause
/// ("no such column: note"), <c>a /* c */ = 1</c> matched every row, <c>-- it's</c> matched none, a leading comment
/// was an "Unsupported SQL statement" and <c>SET b = 'z' /* c */</c> stored the comment text. A <c>--</c> or
/// <c>/*</c> inside a string or a quoted name is data. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class SqlCommentTests : IDisposable
{
    private static readonly string[] ThreeRows =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "INSERT INTO t VALUES (2, 'a--b')",
        "INSERT INTO t VALUES (3, 'y')",
    ];

    private static readonly string[] TwoRows =
    [
        "CREATE TABLE t(a INTEGER, b TEXT)",
        "INSERT INTO t VALUES (4, 'x')",
        "INSERT INTO t VALUES (6, 'y')",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqlCommentTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SqlComment_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SqlComment_Scdb_{Guid.NewGuid():N}.scdb");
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
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 -- here", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t -- here", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT a FROM t ORDER BY a DESC -- here", ["3", "2", "1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a > 1 ORDER BY a -- note", ["2", "3"], null),
        new([.. ThreeRows], "SELECT a FROM t ORDER BY a LIMIT 2 -- x", ["1", "2"], null),
        new([.. ThreeRows], "SELECT a, b FROM t WHERE b = 'x' -- it's", ["1|x"], null),
        new([.. ThreeRows], "SELECT COUNT(*) FROM t -- x", ["3"], null),
        new([.. ThreeRows], "SELECT COUNT(*) FROM t WHERE a > 1 -- x", ["2"], null),
        new([.. ThreeRows], "SELECT b, COUNT(*) FROM t GROUP BY b ORDER BY b -- x", ["a--b|1", "x|1", "y|1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE b = 'a--b'", ["2"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE b = 'a--b' -- tail", ["2"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE b = 'a/*b'", [], null),
        new([.. ThreeRows], "/* lead */ SELECT a FROM t ORDER BY a", ["1", "2", "3"], null),
        new([.. ThreeRows], "-- lead\nSELECT a FROM t ORDER BY a", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT a -- c1\nFROM t -- c2\nWHERE a = 1", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 /* tail */", ["1"], null),
        new([.. ThreeRows], "SELECT a /* c */ FROM t ORDER BY a", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a /* c */ = 1", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 OR -- x\n b = 'y' ORDER BY a", ["1", "3"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 --", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1--x", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 /* -- */", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 -- */", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 -- 'unclosed", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 -- \"unclosed", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 -- here;and here", ["1"], null),
        new([.. ThreeRows], "SELECT t.a, u.a FROM t JOIN t AS u ON u.a = t.a WHERE t.a = 2 -- x", ["2|2"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = (SELECT MAX(a) FROM t) -- x", ["3"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = (SELECT MAX(a) -- inner\nFROM t)", ["3"], null),
        new([.. ThreeRows], "SELECT 1 -- x", ["1"], null),
        new([.. ThreeRows], "WITH c AS (SELECT 1 AS x) SELECT x FROM c -- x", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a IN (1, 2) ORDER BY a -- x", ["1", "2"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE b LIKE 'x%' -- x", ["1"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a BETWEEN 1 AND 2 ORDER BY a -- x", ["1", "2"], null),
        new([.. ThreeRows], "SELECT DISTINCT b FROM t WHERE a = 1 -- x", ["x"], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE a = 1 /* multi\nline */", ["1"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'z' WHERE a = 1 -- x"], "SELECT a, b FROM t ORDER BY a", ["1|z", "2|a--b", "3|y"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'z' -- x"], "SELECT a, b FROM t ORDER BY a", ["1|z", "2|z", "3|z"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'z' -- set\nWHERE a = 2"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|z", "3|y"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'z' /* c */ WHERE a = 3"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|z"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'a--b' WHERE a = 1"], "SELECT a, b FROM t ORDER BY a", ["1|a--b", "2|a--b", "3|y"], null),
        new([.. ThreeRows, "UPDATE t SET b = 'q' WHERE b = 'a--b' -- x"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|q", "3|y"], null),
        new([.. ThreeRows, "DELETE FROM t WHERE a = 1 -- x"], "SELECT a FROM t ORDER BY a", ["2", "3"], null),
        new([.. ThreeRows, "DELETE FROM t WHERE a = 1 /* x */"], "SELECT a FROM t ORDER BY a", ["2", "3"], null),
        new([.. ThreeRows, "DELETE FROM t -- all\nWHERE a = 2"], "SELECT a FROM t ORDER BY a", ["1", "3"], null),
        new([.. ThreeRows, "DELETE FROM t WHERE b = 'a--b'"], "SELECT a FROM t ORDER BY a", ["1", "3"], null),
        new([.. ThreeRows, "INSERT INTO t VALUES (9, 'q') -- x"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|y", "9|q"], null),
        new([.. ThreeRows, "INSERT INTO t (a, b) VALUES (9, 'q') /* x */"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|y", "9|q"], null),
        new([.. ThreeRows, "INSERT INTO t VALUES (9, 'q--r')"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|y", "9|q--r"], null),
        new([.. ThreeRows, "INSERT INTO t VALUES (9, 'q') -- it's"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|y", "9|q"], null),
        new([.. ThreeRows, "-- lead\nINSERT INTO t VALUES (9, 'q')"], "SELECT a, b FROM t ORDER BY a", ["1|x", "2|a--b", "3|y", "9|q"], null),
        new(["CREATE TABLE t(a INTEGER) -- x", "INSERT INTO t VALUES (1)"], "SELECT a FROM t", ["1"], null),
        new(["CREATE TABLE t(a INTEGER, -- first\n b TEXT)", "INSERT INTO t VALUES (1, 'x')"], "SELECT a, b FROM t", ["1|x"], null),
        new([.. TwoRows], "SELECT a - -1 FROM t ORDER BY a", ["5", "7"], null),
        new([.. TwoRows], "SELECT a-1 FROM t ORDER BY a", ["3", "5"], null),
        new([.. TwoRows], "SELECT a / 2 FROM t ORDER BY a", ["2", "3"], null),
        new([.. TwoRows], "SELECT a/2 FROM t ORDER BY a -- half", ["2", "3"], null),
        new([.. TwoRows], "SELECT a /2/ 1 FROM t ORDER BY a", ["2", "3"], null),
        new([.. TwoRows], "SELECT '--' FROM t WHERE a = 4", ["--"], null),
        new([.. TwoRows], "SELECT '/* x */' FROM t WHERE a = 4", ["/* x */"], null),
        new([.. TwoRows], "SELECT 'it''s -- ok' FROM t WHERE a = 4 -- c", ["it's -- ok"], null),
        new(["CREATE TABLE u(\"c--d\" INTEGER)", "INSERT INTO u VALUES (5)"], "SELECT \"c--d\" FROM u", ["5"], null),
        new(["CREATE TABLE u(\"c/*d\" INTEGER)", "INSERT INTO u VALUES (5)"], "SELECT \"c/*d\" FROM u -- c", ["5"], null),
        new(["CREATE TABLE u([c--d] INTEGER)", "INSERT INTO u VALUES (5)"], "SELECT [c--d] FROM u", ["5"], null),
        new(["CREATE TABLE u(`c--d` INTEGER)", "INSERT INTO u VALUES (5)"], "SELECT `c--d` FROM u", ["5"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE b = 'x' /* unclosed", ["4"], null),
        new([.. TwoRows, "INSERT INTO t SELECT a + 10, b FROM t -- copy"], "SELECT a, b FROM t ORDER BY a", ["4|x", "6|y", "14|x", "16|y"], null),
        new([.. TwoRows], "WITH c AS (SELECT a FROM t -- in cte\n) SELECT a FROM c ORDER BY a", ["4", "6"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a IN (SELECT a FROM t /* x */ WHERE b = 'y')", ["6"], null),
        new([.. TwoRows], "SELECT COUNT(*) /* n */ AS n FROM t", ["2"], null),
        new([.. TwoRows], "SELECT a AS -- alias\n v FROM t ORDER BY v", ["4", "6"], null),
        new([.. TwoRows], "SELECT a FROM t ORDER BY a DESC /* d */ LIMIT 1", ["6"], null),
        new([.. TwoRows], "SELECT CASE WHEN a > 5 THEN 'big' -- yes\n ELSE 'small' END FROM t ORDER BY a", ["small", "big"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = 4 --\r\n AND b = 'x'", ["4"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = 4 /**/", ["4"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = 4 /***/", ["4"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = 4 /* a */ /* b */ -- c", ["4"], null),
        new([.. TwoRows, "UPDATE t SET b = 'z' WHERE a = 4 /* x */ -- y"], "SELECT a, b FROM t ORDER BY a", ["4|z", "6|y"], null),
        new([.. TwoRows, "UPDATE t SET a = a + 1 -- bump"], "SELECT a FROM t ORDER BY a", ["5", "7"], null),
        new([.. TwoRows, "UPDATE t SET b = 'q', -- first\n a = 9 WHERE a = 6"], "SELECT a, b FROM t ORDER BY a", ["4|x", "9|q"], null),
        new([.. TwoRows, "INSERT INTO t (a, -- the a\n b) VALUES (/* v */ 7, 'w')"], "SELECT a, b FROM t ORDER BY a", ["4|x", "6|y", "7|w"], null),
        new([.. TwoRows, "INSERT OR REPLACE INTO t VALUES (8, 'r') -- x"], "SELECT a, b FROM t ORDER BY a", ["4|x", "6|y", "8|r"], null),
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
    public void Script_WithComments_MatchesSqlite(bool singleFile, int index)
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
    public void Parameters_BesideComments_AreBoundAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var statement in ThreeRows)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(["x"], Rows(db, "SELECT b FROM t WHERE a = @a -- the key", new() { ["a"] = 1 }));
            Assert.Equal(["y"], Rows(db, "SELECT b FROM t /* @a */ WHERE a = @a", new() { ["a"] = 3 }));

            db.ExecuteSQL("UPDATE t SET b = @b -- new value\nWHERE a = @a", new() { ["a"] = 2, ["b"] = "q" });
            db.ExecuteSQL("INSERT INTO t VALUES (@a, @b) /* added */", new() { ["a"] = 4, ["b"] = "w" });
            db.ExecuteSQL("DELETE FROM t WHERE a = @a -- gone", new() { ["a"] = 3 });

            Assert.Equal(["1|x", "2|q", "4|w"], Rows(db, "SELECT a, b FROM t ORDER BY a"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Statement_OnlyComments_DoesNothing(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var statement in ThreeRows)
            {
                db.ExecuteSQL(statement);
            }

            db.ExecuteSQL("-- nothing to run");
            db.ExecuteSQL("/* nothing */");

            Assert.Empty(db.ExecuteQuery("-- nothing to read"));
            Assert.Equal(["1", "2", "3"], Rows(db, "SELECT a FROM t ORDER BY a"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT a FROM t -- note", "SELECT a FROM t")]
    [InlineData("/* lead */ SELECT a FROM t", "SELECT a FROM t")]
    [InlineData("SELECT a /* c */ FROM t", "SELECT a   FROM t")]
    [InlineData("SELECT a -- c\nFROM t", "SELECT a  \nFROM t")]
    [InlineData("SELECT 'a--b', \"c/*d\", [e--f], `g--h` FROM t", "SELECT 'a--b', \"c/*d\", [e--f], `g--h` FROM t")]
    [InlineData("SELECT 'it''s -- data' FROM t -- it's", "SELECT 'it''s -- data' FROM t")]
    [InlineData("SELECT a FROM t /* unclosed", "SELECT a FROM t")]
    [InlineData("SELECT a - -1, a / 2 FROM t", "SELECT a - -1, a / 2 FROM t")]
    [InlineData("-- only", "")]
    public void Strip_Statement_RemovesCommentsAsSqliteReadsThem(string sql, string expected)
    {
        Assert.Equal(expected, SqlComments.Strip(sql));
    }

    [Fact]
    public void Strip_NoComment_ReturnsSameInstance()
    {
        const string sql = "SELECT a - 1 FROM t WHERE b = '/'";
        Assert.Same(sql, SqlComments.Strip(sql));
    }

    private static List<string> Rows(IDatabase db, string sql, Dictionary<string, object?>? parameters = null) =>
        [.. db.ExecuteQuery(sql, parameters).Select(static r => string.Join("|", r.Values.Select(Text)))];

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
