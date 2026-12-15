// <copyright file="AstIsNullTests.cs" company="MPCoreDeveloper">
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
/// <c>IS NULL</c> and <c>IS NOT NULL</c> on the AST path — a statement with a subquery, or a searched CASE in its
/// select list — threw "Operator 'IS NULL' is not supported in AST WHERE evaluation": the parser builds them, and the
/// evaluator knew only <c>IS SOME</c> and <c>IS NONE</c>.
/// </summary>
public sealed class AstIsNullTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AstIsNullTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstIsNull_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstIsNull_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string, bool> Statements => new()
    {
        // a subquery sends the statement to the AST path
        { "SELECT name FROM parent p WHERE kind IS NULL OR EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "a,d", false },
        { "SELECT name FROM parent p WHERE kind IS NULL OR EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "a,d", true },
        { "SELECT name FROM parent p WHERE kind IS NOT NULL AND NOT EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "b,c", false },
        { "SELECT name FROM parent p WHERE kind IS NOT NULL AND NOT EXISTS (SELECT 1 FROM child c WHERE c.parent_id = p.id) ORDER BY name", "b,c", true },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_IsNullOnAstPath_FiltersTheRows(string sql, string expected, bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_SearchedCaseWithIsNull_TakesTheMatchingArm(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery(
                "SELECT name, CASE WHEN kind = 'v' THEN 'view' WHEN kind IS NULL THEN 'none' ELSE 'other' END AS what FROM parent ORDER BY name");
            Assert.Equal("a:other|b:view|c:view|d:none", string.Join("|", rows.Select(static r => $"{r["name"]}:{r["what"]}")));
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
        db.ExecuteSQL("INSERT INTO parent VALUES (4, 'd', NULL)");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'x')");
    }
}
