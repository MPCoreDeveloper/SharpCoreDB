// <copyright file="JoinNaturalUsingCommaTests.cs" company="MPCoreDeveloper">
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
/// NATURAL joins, USING joins and comma joins on both storages, plus the self-join ON condition. A NATURAL join was
/// taken for a cross join (the word became the first table's alias), USING matched no join at all and failed with
/// "no such column", a comma join silently answered the first table's rows only, and an `operand = operand` ON condition
/// was compared in both orientations against either row, so `FROM a x JOIN a y ON y.b_id = x.id` matched an extra row.
/// Every expected result is SQLite 3.49's over the fixture below.
/// </summary>
public sealed class JoinNaturalUsingCommaTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinNaturalUsingCommaTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinNatural_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinNatural_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>Statements answered by the legacy join path (no aggregate, subquery or parameter).</summary>
    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id, name, label FROM a JOIN b USING (id) ORDER BY id", ["1|x|p", "2|y|q", "3|z|NULL"]),
        ("SELECT a.id, b.label FROM a JOIN b USING (id) WHERE a.id < 3 ORDER BY a.id", ["1|p", "2|q"]),
        ("SELECT a.id, b.label FROM a JOIN b USING (\"id\") ORDER BY a.id", ["1|p", "2|q", "3|NULL"]),
        ("SELECT id, name, label FROM a NATURAL JOIN b ORDER BY id", ["1|x|p", "2|y|q", "3|z|NULL"]),
        ("SELECT a.id, b.label FROM a NATURAL LEFT JOIN b ORDER BY a.id", ["1|p", "2|q", "3|NULL", "4|NULL"]),
        ("SELECT a.id, b.label FROM a LEFT JOIN b USING (id) ORDER BY a.id", ["1|p", "2|q", "3|NULL", "4|NULL"]),
        ("SELECT a.id AS aid, e.name AS ename FROM a NATURAL RIGHT JOIN e ORDER BY e.id", ["1|x", "2|y", "NULL|w"]),
        ("SELECT a.id AS aid, e.name AS ename FROM a FULL OUTER JOIN e USING (id) ORDER BY aid, ename",
            ["NULL|w", "1|x", "2|y", "3|NULL", "4|NULL"]),
        ("SELECT a.id, c.name, c.v FROM a NATURAL JOIN c ORDER BY a.id", ["1|x|c1"]),
        ("SELECT a.id, c.name, c.v FROM a JOIN c USING (id, name) ORDER BY a.id", ["1|x|c1"]),
        ("SELECT a.id, d.v FROM a NATURAL JOIN d ORDER BY a.id, d.v LIMIT 3", ["1|d1", "1|d2", "2|d1"]),
        ("SELECT a.id, b.label FROM a, b WHERE a.id = b.id ORDER BY a.id", ["1|p", "2|q", "3|NULL"]),
        ("SELECT x.id AS xid, y.id AS yid FROM a x, a y WHERE x.id < y.id ORDER BY x.id, y.id",
            ["1|2", "1|3", "1|4", "2|3", "2|4", "3|4"]),
        ("SELECT a.id, b.label, d.v FROM a, b, d WHERE a.id = b.id AND d.k = a.id ORDER BY a.id", ["1|p|d1", "2|q|d2"]),
        ("SELECT a.id, b.label, d.v FROM a JOIN b ON a.id = b.id, d ORDER BY a.id, d.k",
            ["1|p|d1", "1|p|d2", "2|q|d1", "2|q|d2", "3|NULL|d1", "3|NULL|d2"]),
        ("SELECT a.id, b.label, d.v FROM a, b JOIN d ON d.k = b.id WHERE a.id = b.id ORDER BY a.id", ["1|p|d1", "2|q|d2"]),
        ("SELECT a.id, b.label FROM a CROSS JOIN b ON a.id = b.id ORDER BY a.id", ["1|p", "2|q", "3|NULL"]),
        ("SELECT x.id AS xid, y.id AS yid FROM a x JOIN a y ON y.b_id = x.id WHERE x.id < 3 ORDER BY x.id, y.id",
            ["1|1", "1|2", "2|3"]),
        ("SELECT x.id AS xid, y.name AS yname FROM a x NATURAL JOIN a y ORDER BY x.id", ["1|x", "3|z"]),
        ("SELECT id, x, y FROM s JOIN t2 USING (id) ORDER BY id", ["1|a|c", "2|b|d"]),
        ("SELECT * FROM s NATURAL JOIN t2 ORDER BY id", ["1|a|c", "2|b|d"]),
        ("SELECT * FROM s JOIN t2 USING (id) ORDER BY id", ["1|a|c", "2|b|d"]),
    ];

    /// <summary>Statements the dispatcher answers on the AST path: aggregates and subqueries over joins.</summary>
    private static readonly (string Sql, string[] Rows)[] AstStatements =
    [
        ("SELECT COUNT(*) FROM a NATURAL JOIN b", ["3"]),
        ("SELECT COUNT(*) FROM a NATURAL JOIN d", ["8"]),
        ("SELECT COUNT(*) FROM a x JOIN a y ON y.b_id = x.id", ["3"]),
        ("SELECT a.id, b.label FROM a NATURAL JOIN b WHERE a.id < (SELECT 3) ORDER BY a.id", ["1|p", "2|q"]),
        ("SELECT id, label FROM a JOIN b USING (id) WHERE id IN (SELECT id FROM b WHERE id < 3) ORDER BY id", ["1|p", "2|q"]),
        ("SELECT a.id, b.label FROM a, b WHERE a.id = b.id AND a.id IN (SELECT id FROM b WHERE id >= 2) ORDER BY a.id",
            ["2|q", "3|NULL"]),
        ("SELECT a.id, b.label, d.v FROM a JOIN b ON a.id = b.id JOIN d ON d.k = a.id WHERE d.k IN (SELECT k FROM d) ORDER BY a.id",
            ["1|p|d1", "2|q|d2"]),
        ("SELECT * FROM s NATURAL JOIN t2 WHERE s.id IN (SELECT id FROM t2) ORDER BY id", ["1|a|c", "2|b|d"]),
    ];

    /// <summary>Parameterised joins, one per path: a typed comma join, a bound USING join and a bound self-join.</summary>
    private static readonly (string Sql, Dictionary<string, object?> Parameters, string[] Rows)[] ParameterStatements =
    [
        ("SELECT a.id, b.label FROM a, b WHERE a.id = b.id AND a.id >= @min ORDER BY a.id",
            new() { ["@min"] = 2 }, ["2|q", "3|NULL"]),
        ("SELECT a.id, b.label FROM a JOIN b USING (id) WHERE a.id > @min ORDER BY a.id",
            new() { ["@min"] = 1 }, ["2|q", "3|NULL"]),
        ("SELECT x.id AS xid, y.id AS yid FROM a x JOIN a y ON y.b_id = x.id WHERE x.id < @max ORDER BY x.id, y.id",
            new() { ["@max"] = 3 }, ["1|1", "1|2", "2|3"]),
        ("SELECT id, y FROM s JOIN t2 USING (id) WHERE s.id >= @min ORDER BY id",
            new() { ["@min"] = 2 }, ["2|d"]),
    ];

    /// <summary>Joins SQLite refuses, with the message it gives.</summary>
    private static readonly (string Sql, string Message)[] ErrorStatements =
    [
        ("SELECT a.id FROM a JOIN b USING (label) ORDER BY a.id",
            "cannot join using column label - column not present in both tables"),
        ("SELECT a.id FROM a JOIN b USING (nope) ORDER BY a.id",
            "cannot join using column nope - column not present in both tables"),
        ("SELECT COUNT(*) FROM a JOIN b USING (nope)",
            "cannot join using column nope - column not present in both tables"),
        ("SELECT a.id FROM a NATURAL JOIN b ON a.id = b.id",
            "NATURAL join may not have an ON or USING clause"),
        ("SELECT COUNT(*) FROM a NATURAL JOIN b ON a.id = b.id",
            "NATURAL join may not have an ON or USING clause"),
        ("SELECT a.id FROM a JOIN b USING (id) ON a.id = b.id",
            "USING clause may not be followed by ON"),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages => Expand(Statements);

    public static TheoryData<string, string[], bool> AstStatementsOnBothStorages => Expand(AstStatements);

    public static TheoryData<string, Dictionary<string, object?>, string[], bool> ParameterStatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, Dictionary<string, object?>, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, parameters, rows) in ParameterStatements)
                {
                    data.Add(sql, parameters, rows, singleFile);
                }
            }

            return data;
        }
    }

    public static TheoryData<string, string, bool> ErrorStatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, message) in ErrorStatements)
                {
                    data.Add(sql, message, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteQuery_Join_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(expected, Execute(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(AstStatementsOnBothStorages))]
    public void ExecuteQuery_JoinOnAstPath_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(expected, Execute(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(ParameterStatementsOnBothStorages))]
    public void ExecuteQuery_ParameterizedJoin_AnswersAsSqlite(
        string sql, Dictionary<string, object?> parameters, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(sql, parameters);
            Assert.Equal(expected, rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(ErrorStatementsOnBothStorages))]
    public void ExecuteQuery_InvalidJoin_IsRefusedAsSqlite(string sql, string message, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var exception = Record.Exception(() => db.ExecuteQuery(sql));
            Assert.NotNull(exception);
            Assert.Contains(message, exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Execute(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static row => string.Join("|", row.Values.Select(Text)));

    private static string Text(object? value)
    {
        if (value is null or DBNull)
        {
            return "NULL";
        }

        return value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? string.Empty;
    }

    private static TheoryData<string, string[], bool> Expand((string Sql, string[] Rows)[] statements)
    {
        var data = new TheoryData<string, string[], bool>();
        foreach (var singleFile in (bool[])[false, true])
        {
            foreach (var (sql, rows) in statements)
            {
                data.Add(sql, rows, singleFile);
            }
        }

        return data;
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        foreach (var sql in Fixture)
        {
            db.ExecuteSQL(sql);
        }

        return db;
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE a (id INTEGER, name TEXT, score REAL, flag INTEGER, b_id INTEGER)",
        "INSERT INTO a VALUES (1, 'x', 1.5, 1, 1)",
        "INSERT INTO a VALUES (2, 'y', NULL, 0, 1)",
        "INSERT INTO a VALUES (3, 'z', 3.0, 1, 2)",
        "INSERT INTO a VALUES (4, NULL, 2.5, NULL, NULL)",
        "CREATE TABLE b (id INTEGER, label TEXT)",
        "INSERT INTO b VALUES (1, 'p')",
        "INSERT INTO b VALUES (2, 'q')",
        "INSERT INTO b VALUES (3, NULL)",
        "CREATE TABLE c (id INTEGER, name TEXT, v TEXT)",
        "INSERT INTO c VALUES (1, 'x', 'c1')",
        "INSERT INTO c VALUES (2, 'yy', 'c2')",
        "INSERT INTO c VALUES (5, 'x', 'c5')",
        "CREATE TABLE d (k INTEGER, v TEXT)",
        "INSERT INTO d VALUES (1, 'd1')",
        "INSERT INTO d VALUES (2, 'd2')",
        "CREATE TABLE e (id INTEGER, name TEXT)",
        "INSERT INTO e VALUES (1, 'x')",
        "INSERT INTO e VALUES (2, 'y')",
        "INSERT INTO e VALUES (10, 'w')",
        "CREATE TABLE s (id INTEGER, x TEXT)",
        "INSERT INTO s VALUES (1, 'a')",
        "INSERT INTO s VALUES (2, 'b')",
        "CREATE TABLE t2 (id INTEGER, y TEXT)",
        "INSERT INTO t2 VALUES (1, 'c')",
        "INSERT INTO t2 VALUES (2, 'd')",
    ];
}
