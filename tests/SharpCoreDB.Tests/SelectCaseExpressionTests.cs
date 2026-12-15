// <copyright file="SelectCaseExpressionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #685: a CASE expression in the select list was ignored, and the statement answered with every column of
/// the table. CASE is evaluated per row in both forms SQLite has: the simple form (<c>CASE x WHEN v THEN …</c>),
/// which compares with <c>=</c> so a NULL subject matches no arm, and the searched form
/// (<c>CASE WHEN condition THEN …</c>). The first arm that matches wins; with none, ELSE, or NULL without it.
/// </summary>
public sealed class SelectCaseExpressionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SelectCaseExpressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectCase_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectCase_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string> Statements => new()
    {
        // simple form; d has a NULL kind, which matches no arm
        { "SELECT name, CASE kind WHEN 'r' THEN 'table' ELSE 'view' END AS what FROM parent ORDER BY name", "a:table|b:view|c:view|d:view" },
        // searched form, arms tried in order
        { "SELECT name, CASE WHEN score >= 10 THEN 'high' WHEN score >= 5 THEN 'mid' ELSE 'low' END AS what FROM parent ORDER BY name", "a:high|b:mid|c:low|d:low" },
        // no ELSE: NULL
        { "SELECT name, CASE kind WHEN 'r' THEN 'table' END AS what FROM parent ORDER BY name", "a:table|b:NULL|c:NULL|d:NULL" },
        // a condition meeting NULL is unknown, so the arm does not match
        { "SELECT name, CASE WHEN kind = 'v' THEN 'view' WHEN kind IS NULL THEN 'none' ELSE 'other' END AS what FROM parent ORDER BY name", "a:other|b:view|c:view|d:none" },
        // nested CASE, and a computed THEN
        { "SELECT name, CASE kind WHEN 'v' THEN CASE WHEN score > 6 THEN 'big view' ELSE 'small view' END ELSE upper(name) END AS what FROM parent ORDER BY name", "a:A|b:big view|c:small view|d:D" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_CaseInSelectList_Directory_EvaluatesPerRow(string sql, string expected)
        => AssertRows(_dirPath, sql, expected);

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_CaseInSelectList_SingleFile_EvaluatesPerRow(string sql, string expected)
        => AssertRows(_scdbPath, sql, expected);

    [Fact]
    public void ExecuteQuery_CaseInSelectList_ReturnsOnlyTheSelectedColumns()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            Seed(db);
            var row = db.ExecuteQuery("SELECT name, CASE kind WHEN 'r' THEN 'table' ELSE 'view' END AS what FROM parent ORDER BY name")[0];
            Assert.Equal(["name", "what"], row.Keys.ToArray());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private void AssertRows(string path, string sql, string expected)
    {
        var db = _factory.Create(path, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery(sql);
            var actual = string.Join("|", rows.Select(static r => $"{r["name"]}:{(r.TryGetValue("what", out var v) && v is not null and not DBNull ? v : "NULL")}"));
            Assert.Equal(expected, actual);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void Seed(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE parent (id INTEGER, name TEXT, kind TEXT, score INTEGER)");
        db.ExecuteSQL("INSERT INTO parent VALUES (1, 'a', 'r', 12)");
        db.ExecuteSQL("INSERT INTO parent VALUES (2, 'b', 'v', 7)");
        db.ExecuteSQL("INSERT INTO parent VALUES (3, 'c', 'v', 3)");
        db.ExecuteSQL("INSERT INTO parent VALUES (4, 'd', NULL, 0)");
    }
}
