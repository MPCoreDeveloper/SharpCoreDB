// <copyright file="ColumnNameCaseTests.cs" company="MPCoreDeveloper">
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
/// SQLite matches column names without case: <c>WHERE A = 1</c> reads the column <c>a</c>. The single-table paths
/// looked a column up as written, so a name in another case read as no column: <c>WHERE A = 1</c> matched no row,
/// <c>WHERE A IS NULL</c> matched every row, <c>DELETE FROM t WHERE A = 1</c> deleted nothing, <c>SELECT A</c> and
/// <c>SET S = …</c> were refused, <c>INSERT INTO t (A, S)</c> failed, and a primary-key or index lookup in another
/// case found nothing. Each expected result is SQLite 3.53's, on both storages.
/// </summary>
public sealed class ColumnNameCaseTests : IDisposable
{
    private static readonly string[] TwoRows =
    [
        "CREATE TABLE t(a INTEGER, s TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "INSERT INTO t VALUES (2, 'y')",
    ];

    private static readonly string[] TwoRowsAndU =
    [
        .. TwoRows,
        "CREATE TABLE u(a INTEGER, b TEXT)",
        "INSERT INTO u VALUES (1, 'p')",
        "INSERT INTO u VALUES (2, 'q')",
    ];

    private static readonly string[] ThreeRows =
    [
        "CREATE TABLE t(a INTEGER, s TEXT)",
        "INSERT INTO t VALUES (1, 'y')",
        "INSERT INTO t VALUES (2, 'x')",
        "INSERT INTO t VALUES (3, 'x')",
    ];

    private static readonly string[] Products =
    [
        "CREATE TABLE p(Id INTEGER PRIMARY KEY, Name TEXT, Qty INTEGER)",
        "INSERT INTO p VALUES (1, 'ann', 5)",
        "INSERT INTO p VALUES (2, 'bob', 7)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public ColumnNameCaseTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_ColumnNameCase_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_ColumnNameCase_Scdb_{Guid.NewGuid():N}.scdb");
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
        new([.. TwoRows], "SELECT a FROM t WHERE A = 1", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A > 1", ["2"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE S = 'x'", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE S LIKE 'x%'", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A IN (1)", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A IS NULL", [], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A IS NOT NULL ORDER BY a", ["1", "2"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A BETWEEN 1 AND 1", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A + 0 = 1", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = 1 AND S = 'x'", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE A = 2 OR S = 'x' ORDER BY a", ["1", "2"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE NOT (A = 1)", ["2"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE \"A\" = 1", ["1"], null),
        new([.. TwoRows], "SELECT A FROM t ORDER BY A DESC", ["2", "1"], null),
        new([.. TwoRows], "SELECT A, S FROM t ORDER BY a", ["1|x", "2|y"], null),
        new([.. TwoRows], "SELECT upper(S) FROM t ORDER BY a", ["X", "Y"], null),
        new([.. TwoRows], "SELECT a FROM t ORDER BY S DESC", ["2", "1"], null),
        new([.. TwoRows], "SELECT T.a FROM t WHERE T.A = 1", ["1"], null),
        new([.. TwoRows], "SELECT t.A FROM t WHERE t.S = 'y'", ["2"], null),
        new([.. TwoRows], "SELECT COUNT(*) FROM t WHERE A = 1", ["1"], null),
        new([.. TwoRows], "SELECT SUM(A), MAX(S) FROM t", ["3|y"], null),
        new([.. TwoRows], "SELECT S, COUNT(*) FROM t GROUP BY S ORDER BY S", ["x|1", "y|1"], null),
        new([.. TwoRows], "SELECT s, COUNT(*) FROM t GROUP BY S HAVING SUM(A) > 1", ["y|1"], null),
        new([.. TwoRows], "SELECT DISTINCT S FROM t ORDER BY s", ["x", "y"], null),
        new([.. TwoRows], "SELECT a FROM T WHERE a = 1", ["1"], null),
        new([.. TwoRows], "SELECT a FROM t LIMIT 1 OFFSET 0", ["1"], null),
        new([.. TwoRows, "UPDATE t SET S = 'z' WHERE A = 1"], "SELECT s FROM t ORDER BY a", ["z", "y"], null),
        new([.. TwoRows, "UPDATE t SET s = S || '!' WHERE a = 2"], "SELECT s FROM t ORDER BY a", ["x", "y!"], null),
        new([.. TwoRows, "UPDATE t SET A = A + 10"], "SELECT a FROM t ORDER BY a", ["11", "12"], null),
        new([.. TwoRows, "DELETE FROM t WHERE A = 1"], "SELECT a FROM t ORDER BY a", ["2"], null),
        new([.. TwoRows, "DELETE FROM t WHERE S IN ('x', 'y')"], "SELECT a FROM t ORDER BY a", [], null),
        new([.. TwoRows, "INSERT INTO t (A, S) VALUES (3, 'w')"], "SELECT a, s FROM t ORDER BY a", ["1|x", "2|y", "3|w"], null),
        new([.. TwoRows, "INSERT INTO t (S, A) VALUES ('w', 3)"], "SELECT a, s FROM t ORDER BY a", ["1|x", "2|y", "3|w"], null),
        new([.. Products], "SELECT name FROM p WHERE id = 2", ["bob"], null),
        new([.. Products], "SELECT Name FROM p WHERE ID = 1", ["ann"], null),
        new([.. Products], "SELECT NAME, QTY FROM p WHERE id = 2", ["bob|7"], null),
        new([.. Products], "SELECT name FROM p WHERE NAME = 'bob'", ["bob"], null),
        new([.. Products], "SELECT id FROM p ORDER BY QTY DESC", ["2", "1"], null),
        new([.. Products, "UPDATE p SET qty = 9 WHERE ID = 1"], "SELECT Qty FROM p ORDER BY Id", ["9", "7"], null),
        new([.. Products, "UPDATE p SET NAME = 'cy' WHERE id = 2"], "SELECT name FROM p ORDER BY id", ["ann", "cy"], null),
        new([.. Products, "DELETE FROM p WHERE ID = 2"], "SELECT Id FROM p", ["1"], null),
        new([.. Products, "INSERT INTO p (id, name, qty) VALUES (3, 'dee', 1)"], "SELECT Name FROM p WHERE Id = 3", ["dee"], null),
        new([.. Products, "CREATE INDEX ix ON p(name)"], "SELECT id FROM p WHERE NAME = 'ann'", ["1"], null),
        new([.. Products, "CREATE INDEX ix ON p(NAME)"], "SELECT id FROM p WHERE name = 'bob'", ["2"], null),
        new([.. Products], "SELECT id FROM p WHERE id IN (SELECT ID FROM p WHERE QTY > 5)", ["2"], null),
        new([.. Products], "SELECT id, (SELECT MAX(QTY) FROM p) FROM p ORDER BY id", ["1|7", "2|7"], null),
        new([.. Products], "WITH c AS (SELECT Id, Name FROM p) SELECT NAME FROM c WHERE ID = 2", ["bob"], null),
        new([.. Products], "SELECT n FROM (SELECT Name AS N FROM p) WHERE n = 'ann'", ["ann"], null),
        new([.. Products], "SELECT x.NAME FROM (SELECT Name FROM p) x ORDER BY x.name", ["ann", "bob"], null),
        new([.. TwoRowsAndU], "SELECT t.A, u.B FROM t JOIN u ON t.A = u.A ORDER BY t.a", ["1|p", "2|q"], null),
        new([.. TwoRowsAndU], "SELECT T.s FROM t JOIN u ON T.a = U.a WHERE U.B = 'q'", ["y"], null),
        new([.. TwoRowsAndU], "SELECT t.a FROM t LEFT JOIN u ON t.A = u.A WHERE u.B IS NOT NULL ORDER BY t.a", ["1", "2"], null),
        new([.. TwoRowsAndU], "SELECT B FROM t JOIN u ON t.a = u.a WHERE S = 'x'", ["p"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM t AS z WHERE z.A = t.A + 1)", ["1"], null),
        new([.. TwoRows], "SELECT a, ROW_NUMBER() OVER (ORDER BY S DESC) FROM t ORDER BY a", ["1|2", "2|1"], null),
        new([.. TwoRows, "CREATE VIEW v AS SELECT A, S FROM t"], "SELECT s FROM v WHERE A = 2", ["y"], null),
        new([.. TwoRows], "SELECT a FROM t WHERE a = (SELECT MIN(A) FROM t)", ["1"], null),
        new([.. TwoRows], "SELECT CASE WHEN A = 1 THEN S ELSE 'no' END FROM t ORDER BY a", ["x", "no"], null),
        new([.. ThreeRows], "SELECT a AS S FROM t ORDER BY S DESC", ["3", "2", "1"], null),
        new([.. ThreeRows], "SELECT a AS S FROM t WHERE S = 'x' ORDER BY a", ["2", "3"], null),
        new([.. ThreeRows], "SELECT s, a AS A2 FROM t ORDER BY A2 DESC", ["x|3", "x|2", "y|1"], null),
        new([.. ThreeRows], "SELECT a AS A FROM t ORDER BY a DESC", ["3", "2", "1"], null),
        new([.. ThreeRows], "SELECT A AS a FROM t ORDER BY A", ["1", "2", "3"], null),
        new([.. ThreeRows], "SELECT s FROM t WHERE s = 'A' ORDER BY a", [], null),
        new([.. ThreeRows], "SELECT a FROM t WHERE s = \"X\" ORDER BY a", [], null),
        new([.. ThreeRows], "SELECT a FROM t /* A */ WHERE A = 3", ["3"], null),
        new([.. ThreeRows], "SELECT x'41', A FROM t WHERE A = 1", ["BLOB|1"], null),
        new([.. ThreeRows], "SELECT A + 1 AS b FROM t ORDER BY B", ["2", "3", "4"], null),
        new([.. ThreeRows], "SELECT max(A) FROM t", ["3"], null),
        new([.. ThreeRows], "SELECT COUNT(DISTINCT S) FROM t", ["2"], null),
        new([.. ThreeRows], "SELECT S FROM t GROUP BY S HAVING COUNT(A) > 1", ["x"], null),
        new([.. ThreeRows, "INSERT INTO t (A, S) SELECT A + 10, S FROM t WHERE A = 1"], "SELECT a, s FROM t ORDER BY a", ["1|y", "2|x", "3|x", "11|y"], null),
        new([.. ThreeRows, "UPDATE t SET S = upper(S) WHERE A IN (SELECT A FROM t WHERE S = 'x')"], "SELECT s FROM t ORDER BY a", ["y", "X", "X"], null),
        new([.. ThreeRows, "DELETE FROM t WHERE A = (SELECT MAX(A) FROM t)"], "SELECT a FROM t ORDER BY a", ["1", "2"], null),
        new([.. ThreeRows, "INSERT INTO t (A, S) VALUES (4, 'z') ON CONFLICT DO NOTHING"], "SELECT COUNT(*) FROM t", ["4"], null),
        new([.. ThreeRows], "UPDATE t SET S = 'q' WHERE A = 1 RETURNING A, S", ["1|q"], null),
        new([.. ThreeRows], "SELECT T.A, t.S FROM t T WHERE T.A = 2", ["2|x"], null),
        new([.. ThreeRows], "SELECT A FROM t WHERE A BETWEEN 2 AND 3 ORDER BY A LIMIT 1 OFFSET 1", ["3"], null),
        new([.. ThreeRows], "SELECT A, S FROM t ORDER BY S, A", ["2|x", "3|x", "1|y"], null),
    ];

    public static TheoryData<int, bool> Cases()
    {
        var data = new TheoryData<int, bool>();
        for (int i = 0; i < Scripts.Length; i++)
        {
            data.Add(i, false);
            data.Add(i, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Execute_ColumnNameInAnotherCase_IsResolvedAsSqlite(int index, bool singleFile)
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
    [InlineData(false, "SELECT A FROM t ORDER BY a", "A")]
    [InlineData(true, "SELECT A FROM t ORDER BY a", "A")]
    [InlineData(false, "SELECT t.A FROM t ORDER BY a", "A")]
    [InlineData(true, "SELECT t.A FROM t ORDER BY a", "A")]
    [InlineData(false, "SELECT DISTINCT S FROM t ORDER BY s", "S")]
    [InlineData(true, "SELECT DISTINCT S FROM t ORDER BY s", "S")]
    [InlineData(false, "SELECT A AS k FROM t ORDER BY a", "k")]
    [InlineData(true, "SELECT A AS k FROM t ORDER BY a", "k")]
    public void Select_ColumnInAnotherCase_IsNamedAsWritten(bool singleFile, string sql, string name)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var statement in TwoRows)
            {
                db.ExecuteSQL(statement);
            }

            var row = db.ExecuteQuery(sql)[0];
            Assert.Equal(name, Assert.Single(row.Keys));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parameters_ColumnInAnotherCase_IsResolvedAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var statement in Products)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(["bob"], Rows(db, "SELECT name FROM p WHERE ID = @id", new() { ["id"] = 2 }));

            db.ExecuteSQL("UPDATE p SET QTY = @qty WHERE NAME = @name", new() { ["qty"] = 9, ["name"] = "ann" });
            db.ExecuteSQL("INSERT INTO p (ID, NAME, QTY) VALUES (@id, @name, @qty)", new() { ["id"] = 3, ["name"] = "cy", ["qty"] = 1 });
            db.ExecuteSQL("DELETE FROM p WHERE id = @id", new() { ["id"] = 2 });

            Assert.Equal(["1|ann|9", "3|cy|1"], Rows(db, "SELECT Id, Name, Qty FROM p ORDER BY Id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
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
