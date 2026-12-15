// <copyright file="WhereNotTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #685: a WHERE clause whose condition begins with NOT returned no rows and no error, as the parser stopped at
/// the NOT and the statement ran without its condition's result. NOT negates the condition after it, binds tighter
/// than AND and OR, and negates a parenthesised condition or an EXISTS subquery. Every expected result is a strict
/// subset of the table, so a predicate read as always true or always false fails.
/// </summary>
public sealed class WhereNotTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WhereNotTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WhereNot_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WhereNot_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string> Statements => new()
    {
        { "SELECT name FROM parent WHERE NOT kind = 'r' ORDER BY name", "b,c" },
        { "SELECT name FROM parent WHERE NOT (kind = 'r') ORDER BY name", "b,c" },
        { "SELECT name FROM parent WHERE NOT kind = 'r' AND name = 'b' ORDER BY name", "b" },
        { "SELECT name FROM parent WHERE name = 'a' OR NOT kind = 'r' ORDER BY name", "a,b,c" },
        { "SELECT name FROM parent WHERE NOT (name = 'a' OR name = 'b') ORDER BY name", "c" },
        { "SELECT name FROM parent WHERE NOT NOT kind = 'r' ORDER BY name", "a" },
        { "SELECT name FROM parent p WHERE NOT EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "b,c" },
        { "SELECT name FROM parent p WHERE EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "a" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_WhereBeginsWithNot_Directory_ReturnsTheNegatedRows(string sql, string expected)
        => AssertNames(_dirPath, sql, expected);

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_WhereBeginsWithNot_SingleFile_ReturnsTheNegatedRows(string sql, string expected)
        => AssertNames(_scdbPath, sql, expected);

    public static TheoryData<string, bool> NullStatements => new()
    {
        { "SELECT name FROM parent WHERE NOT kind = 'r' ORDER BY name", false },
        { "SELECT name FROM parent WHERE NOT kind = 'r' ORDER BY name", true },
        { "SELECT name FROM parent WHERE NOT NOT kind = 'r' ORDER BY name", false },
        { "SELECT name FROM parent WHERE NOT NOT kind = 'r' ORDER BY name", true },
        { "SELECT name FROM parent WHERE NOT (NOT kind = 'r') ORDER BY name", false },
        { "SELECT name FROM parent WHERE NOT (NOT kind = 'r') ORDER BY name", true },
    };

    [Theory]
    [MemberData(nameof(NullStatements))]
    public void ExecuteQuery_WhereNotOverNull_LeavesTheUnknownRowOut(string sql, bool singleFile)
    {
        // kind = 'r' is UNKNOWN for a NULL kind, and so is its negation: the row is never returned.
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            Seed(db);
            db.ExecuteSQL("INSERT INTO parent VALUES (4, 'd', NULL)");
            var names = db.ExecuteQuery(sql).Select(static r => r["name"]?.ToString()).ToList();
            Assert.DoesNotContain("d", names);
            Assert.NotEmpty(names);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_WhereNotWithParameterOverNull_LeavesTheUnknownRowOut()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            Seed(db);
            db.ExecuteSQL("INSERT INTO parent VALUES (4, 'd', NULL)");
            var rows = db.ExecuteQuery(
                "SELECT name FROM parent WHERE NOT kind = @kind ORDER BY name",
                new Dictionary<string, object?> { ["@kind"] = "r" });
            Assert.Equal("b,c", string.Join(",", rows.Select(static r => r["name"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_WhereNotOnIndexedColumn_ReturnsTheNegatedRows(bool singleFile)
    {
        // An index on the column sends "kind = …" down the index lookup, which read "NOT kind" as the column.
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            Seed(db);
            db.ExecuteSQL("CREATE INDEX ix_parent_kind ON parent (kind)");
            var rows = db.ExecuteQuery("SELECT name FROM parent WHERE NOT kind = 'r' ORDER BY name");
            Assert.Equal("b,c", string.Join(",", rows.Select(static r => r["name"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_WhereNotWithParameter_ReturnsTheNegatedRows()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery(
                "SELECT name FROM parent WHERE NOT kind = @kind ORDER BY name",
                new Dictionary<string, object?> { ["@kind"] = "r" });
            Assert.Equal("b,c", string.Join(",", rows.Select(static r => r["name"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private void AssertNames(string path, string sql, string expected)
    {
        var db = _factory.Create(path, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery(sql);
            Assert.Equal(expected, string.Join(",", rows.Select(static r => r["name"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void Seed(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE parent (id INTEGER, name TEXT, kind TEXT)");
        db.ExecuteSQL("CREATE TABLE child (parent_id INTEGER, label TEXT)");
        db.ExecuteSQL("INSERT INTO parent VALUES (1, 'a', 'r')");
        db.ExecuteSQL("INSERT INTO parent VALUES (2, 'b', 'v')");
        db.ExecuteSQL("INSERT INTO parent VALUES (3, 'c', 'v')");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'y')");
    }
}
