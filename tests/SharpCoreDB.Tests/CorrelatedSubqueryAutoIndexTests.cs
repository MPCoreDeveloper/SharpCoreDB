// <copyright file="CorrelatedSubqueryAutoIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Moq;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A correlated subquery whose WHERE compares an inner column with the enclosing row (<c>b.aid = a.id</c>) is answered
/// from an automatic index, as SQLite's automatic index does: the inner rows are hashed on that column once per
/// statement and each outer row looks up its candidates, instead of comparing every inner row for every outer row. The
/// answers are SQLite 3.53's on directory and single-file storage; the direct-executor cases prove the index is engaged
/// for an equality (and not for an inequality or an OR) without depending on a timing.
/// </summary>
public sealed class CorrelatedSubqueryAutoIndexTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CorrelatedSubqueryAutoIndexTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AutoIndex_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AutoIndex_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id, (SELECT COUNT(*) FROM b WHERE b.aid = a.id) FROM a ORDER BY id", ["1|2", "2|1", "3|2"]),
        ("SELECT id, (SELECT MAX(v) FROM b WHERE b.aid = a.id) FROM a ORDER BY id", ["1|p", "2|LIMIT 1", "3|q"]),
        ("SELECT id, (SELECT COUNT(*) FROM b WHERE a.id = b.aid) FROM a ORDER BY id", ["1|2", "2|1", "3|2"]),
        ("SELECT id, (SELECT COUNT(*) FROM b WHERE aid = a.id) FROM a ORDER BY id", ["1|2", "2|1", "3|2"]),
        ("SELECT name, (SELECT v FROM b WHERE b.aid = a.id AND b.v <> 'p' ORDER BY v LIMIT 1) FROM a ORDER BY id", ["x|ORDER", "y|LIMIT 1", "z|GROUP BY"]),
        ("SELECT id, (SELECT COUNT(*) FROM b WHERE b.aid = a.id + 1) FROM a ORDER BY id", ["1|1", "2|2", "3|0"]),
        ("SELECT id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.aid = a.id AND b.v = 'q') ORDER BY id", ["3"]),
        ("SELECT id FROM a WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.aid = a.id AND b.v = 'p') ORDER BY id", ["2", "3"]),
        ("SELECT id, (SELECT COUNT(*) FROM b WHERE b.aid = a.id OR b.v = 'p') FROM a ORDER BY id", ["1|2", "2|2", "3|3"]),
        ("SELECT id, (SELECT COUNT(*) FROM a AS a2 WHERE a2.id < a.id) FROM a ORDER BY id", ["1|0", "2|1", "3|2"]),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, rows) in Statements)
                {
                    data.Add(sql, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteQuery_CorrelatedSubquery_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_CorrelatedSubqueryWithNulls_AnswersAsSqlite(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE n (id INTEGER, aid INTEGER)");
            db.ExecuteSQL("INSERT INTO n VALUES (1, NULL)");
            db.ExecuteSQL("INSERT INTO n VALUES (2, 1)");
            db.ExecuteSQL("INSERT INTO n VALUES (3, 2)");
            db.ExecuteSQL("CREATE TABLE p (id INTEGER, x INTEGER)");
            db.ExecuteSQL("INSERT INTO p VALUES (1, NULL)");
            db.ExecuteSQL("INSERT INTO p VALUES (2, 2)");
            db.ExecuteSQL("INSERT INTO p VALUES (3, 3)");

            // A NULL in the inner column matches nothing (`= NULL` is never true); a NULL in the outer row matches nothing.
            Assert.Equal(
                ["1|1", "2|1", "3|0"],
                db.ExecuteQuery("SELECT id, (SELECT COUNT(*) FROM n WHERE n.aid = a.id) FROM a ORDER BY id")
                    .Select(static r => string.Join("|", r.Values.Select(Text))));
            Assert.Equal(
                ["1|0", "2|1", "3|0"],
                db.ExecuteQuery("SELECT id, (SELECT COUNT(*) FROM n WHERE n.aid = p.x) FROM p ORDER BY id")
                    .Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteSelect_CorrelatedEqualitySubquery_IsAnsweredFromTheAutomaticIndex()
    {
        var (executor, inner) = CreateExecutor(
            ("a", ["id"], [Row(("id", 1)), Row(("id", 2)), Row(("id", 3))]),
            ("b", ["aid", "v"], [Row(("aid", 1L), ("v", "p")), Row(("aid", 1L), ("v", "q")), Row(("aid", 2L), ("v", "x"))]));
        var node = (SelectNode)SqlParser.ParseStrictWithEnhancedParser(
            "SELECT id, (SELECT COUNT(*) FROM b WHERE b.aid = a.id) FROM a ORDER BY id");

        var rows = executor.ExecuteSelect(node);

        Assert.Equal(["1|2", "2|1", "3|0"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        Assert.Equal(3, executor.AutoIndexLookups);

        // The inner table was read once to build the index, not once per outer row.
        inner.Verify(t => t.Select(null, null, true, false), Times.Once);
    }

    [Fact]
    public void ExecuteSelect_CorrelatedInequalitySubquery_DoesNotUseTheAutomaticIndex()
    {
        var (executor, _) = CreateExecutor(
            ("a", ["id"], [Row(("id", 1)), Row(("id", 2)), Row(("id", 3))]),
            ("b", ["aid", "v"], [Row(("aid", 1L), ("v", "p")), Row(("aid", 1L), ("v", "q")), Row(("aid", 2L), ("v", "x"))]));
        var node = (SelectNode)SqlParser.ParseStrictWithEnhancedParser(
            "SELECT id, (SELECT COUNT(*) FROM b AS a2 WHERE a2.aid < a.id) FROM a ORDER BY id");

        var rows = executor.ExecuteSelect(node);

        Assert.Equal(["1|0", "2|2", "3|3"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        Assert.Equal(0, executor.AutoIndexLookups);
    }

    [Fact]
    public void ExecuteSelect_CorrelatedSubqueryWithOr_DoesNotUseTheAutomaticIndex()
    {
        var (executor, _) = CreateExecutor(
            ("a", ["id"], [Row(("id", 1)), Row(("id", 2)), Row(("id", 3))]),
            ("b", ["aid", "v"], [Row(("aid", 1L), ("v", "p")), Row(("aid", 2L), ("v", "q"))]));
        var node = (SelectNode)SqlParser.ParseStrictWithEnhancedParser(
            "SELECT id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.aid = a.id OR b.v = 'q') ORDER BY id");

        var rows = executor.ExecuteSelect(node);

        Assert.Equal(["1", "2", "3"], rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        Assert.Equal(0, executor.AutoIndexLookups);
    }

    private static (AstExecutor Executor, Mock<ITable> Inner) CreateExecutor(
        (string Name, string[] Columns, Dictionary<string, object>[] Rows) outer,
        (string Name, string[] Columns, Dictionary<string, object>[] Rows) inner)
    {
        var outerMock = new Mock<ITable>(MockBehavior.Strict);
        outerMock.Setup(t => t.Select(null, null, true, false)).Returns(outer.Rows.ToList());
        var innerMock = new Mock<ITable>(MockBehavior.Strict);
        innerMock.Setup(t => t.Columns).Returns(inner.Columns.ToList());
        innerMock.Setup(t => t.Select(null, null, true, false)).Returns(inner.Rows.ToList());
        var tables = new Dictionary<string, ITable>(StringComparer.OrdinalIgnoreCase)
        {
            [outer.Name] = outerMock.Object,
            [inner.Name] = innerMock.Object,
        };
        return (new AstExecutor(tables, noEncrypt: false), innerMock);
    }

    private static Dictionary<string, object> Row(params (string Key, object Value)[] values)
    {
        var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            row[key] = value;
        }

        return row;
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO a VALUES (2, 'y')");
        db.ExecuteSQL("INSERT INTO a VALUES (3, 'z')");
        db.ExecuteSQL("CREATE TABLE b (aid INTEGER, v TEXT)");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'ORDER')");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'p')");
        db.ExecuteSQL("INSERT INTO b VALUES (2, 'LIMIT 1')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'GROUP BY')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'q')");
        return db;
    }
}
