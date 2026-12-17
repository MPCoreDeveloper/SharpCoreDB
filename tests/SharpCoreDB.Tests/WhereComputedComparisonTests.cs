// <copyright file="WhereComputedComparisonTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A WHERE comparison with arithmetic or concatenation in an operand, or written with <c>==</c>, filters as SQLite
/// does. Only a condition holding a parenthesis reached the expression evaluator; the others were read as
/// "column op value", so <c>id + 1 = 2</c> took <c>id</c> as the column and <c>+</c> as the operator. Directory storage
/// matched every row (and <c>UPDATE … WHERE id == 7</c> changed every row), a single file matched none. Each expected
/// answer is SQLite 3.53's over the rows (1, 'ab', 1.5), (3, NULL, NULL) and (7, 'Cd', 2.0).
/// </summary>
public sealed class WhereComputedComparisonTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WhereComputedComparisonTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WhereExpr_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WhereExpr_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Condition, long[] Ids)[] Conditions =
    [
        ("id == 1", [1]),
        ("id + 1 = 2", [1]),
        ("id - 1 = 0", [1]),
        ("2 = id + 1", [1]),
        ("id * 2 > 5", [3, 7]),
        ("id / 2 = 1", [3]),
        ("id % 3 = 1", [1, 7]),
        ("-id = -1", [1]),
        ("id = 2 - 1", [1]),
        ("name || 'x' = 'abx'", [1]),
        ("score * 2 = 3", [1]),
        ("id == 1 OR id == 7", [1, 7]),
        ("NOT id == 1", [3, 7]),
        ("id == 1 AND name == 'ab'", [1]),
        ("id = -1", []),
        ("name <> 'a-b'", [1, 7]),
    ];

    public static TheoryData<string, long[], bool> ConditionsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, long[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (condition, ids) in Conditions)
                {
                    data.Add(condition, ids, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ConditionsOnBothStorages))]
    public void ExecuteQuery_ComputedOrDoubleEqualsComparison_FiltersAsSqlite(string condition, long[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT id FROM t WHERE {condition} ORDER BY id");

            Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_CountStarWithComputedWhereAndLimit_CountsMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("SELECT COUNT(*) FROM t WHERE id + 1 = 2 LIMIT 5");

            Assert.Equal(1L, Convert.ToInt64(Assert.Single(rows).Values.Single(), CultureInfo.InvariantCulture));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("id * 2 > 5", false)]
    [InlineData("id * 2 > 5", true)]
    [InlineData("abs(id) > 2", false)]
    [InlineData("abs(id) > 2", true)]
    public void ExecuteQuery_GroupByAfterComputedWhere_GroupsTheMatches(string condition, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT name FROM t WHERE {condition} GROUP BY name ORDER BY name");

            Assert.Equal([null, "Cd"], rows.Select(static r => r["name"] is DBNull ? null : r["name"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSQL_UpdateAndDeleteWithComputedWhere_ChangeOnlyTheMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("UPDATE t SET name = 'y' WHERE id == 7");
            db.ExecuteSQL("UPDATE t SET name = 'z' WHERE id + 1 = 2");
            db.ExecuteSQL("DELETE FROM t WHERE id * 2 = 6");

            var rows = db.ExecuteQuery("SELECT id, name FROM t ORDER BY id");

            Assert.Equal([1L, 7L], rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
            Assert.Equal(["z", "y"], rows.Select(static r => r["name"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT, score REAL)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab', 1.5)");
        db.ExecuteSQL("INSERT INTO t VALUES (3, NULL, NULL)");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd', 2.0)");
        return db;
    }
}
