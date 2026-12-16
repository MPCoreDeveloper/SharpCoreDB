// <copyright file="JoinWhereTests.cs" company="MPCoreDeveloper">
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
/// A JOIN's WHERE filters as SQLite does. It was evaluated by splitting on the first <c>=</c>: only
/// <c>alias.column = value</c> worked, a condition without <c>=</c> (<c>t.id &gt; 1</c>, <c>IS NULL</c>, <c>IN</c>,
/// <c>LIKE</c>) kept every joined row, and <c>&lt;&gt;</c>, <c>&gt;=</c>, <c>OR</c>, <c>NOT</c>, arithmetic and functions
/// kept none. Each expected answer is SQLite 3.53's over t (1, 'ab'), (3, NULL), (7, 'Cd') and u (10, 1, 'x'),
/// (20, 7, NULL), (30, 3, 'y'), (40, 9, 'z').
/// </summary>
public sealed class JoinWhereTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinWhereTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinWhere_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinWhere_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Condition, long[] Uids)[] InnerJoinConditions =
    [
        ("t.id = 1", [10]),
        ("t.id > 1", [20, 30]),
        ("t.id <> 1", [20, 30]),
        ("u.uid >= 20", [20, 30]),
        ("t.id = 1 OR t.id = 7", [10, 20]),
        ("NOT t.id = 1", [20, 30]),
        ("NOT (t.id = 1 OR t.id = 7)", [30]),
        ("t.name LIKE 'C%'", [20]),
        ("t.name NOT LIKE 'C%'", [10]),
        ("t.name IS NULL", [30]),
        ("t.name IS NOT NULL", [10, 20]),
        ("t.id IN (7, 3)", [20, 30]),
        ("t.id NOT IN (7)", [10, 30]),
        ("t.name IN ('ab', NULL)", [10]),
        ("t.id BETWEEN 2 AND 7", [20, 30]),
        ("t.id NOT BETWEEN 2 AND 5", [10, 20]),
        ("t.id BETWEEN 2 AND 7 AND u.uid < 30", [20]),
        ("t.id + 1 = 2", [10]),
        ("t.id == 7", [20]),
        ("abs(t.id) = 7", [20]),
        ("upper(t.name) = 'CD'", [20]),
        ("u.note = 'x' OR u.note IS NULL", [10, 20]),
        ("id = 3", [30]),
    ];

    public static TheoryData<string, long[], bool> InnerJoinConditionsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, long[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (condition, uids) in InnerJoinConditions)
                {
                    data.Add(condition, uids, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(InnerJoinConditionsOnBothStorages))]
    public void ExecuteQuery_InnerJoinWhere_FiltersAsSqlite(string condition, long[] expected, bool singleFile)
        => AssertIds(expected, singleFile, $"SELECT u.uid FROM t JOIN u ON u.tid = t.id WHERE {condition} ORDER BY u.uid", "uid");

    [Theory]
    [InlineData("t.id > 1", new long[] { 20, 30 }, false)]
    [InlineData("t.id > 1", new long[] { 20, 30 }, true)]
    [InlineData("t.name IS NULL", new long[] { 30, 40 }, false)]
    [InlineData("t.name IS NULL", new long[] { 30, 40 }, true)]
    public void ExecuteQuery_LeftJoinWhere_FiltersAsSqlite(string condition, long[] expected, bool singleFile)
        => AssertIds(expected, singleFile, $"SELECT u.uid FROM u LEFT JOIN t ON t.id = u.tid WHERE {condition} ORDER BY u.uid", "uid");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_ThreeTableJoinWhere_FiltersAsSqlite(bool singleFile)
        => AssertIds([200], singleFile, "SELECT v.vid FROM t JOIN u ON u.tid = t.id JOIN v ON v.uid = u.uid WHERE v.vid > 150 ORDER BY v.vid", "vid");

    private void AssertIds(long[] expected, bool singleFile, string sql, string column)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(r => Convert.ToInt64(r[column], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, NULL)");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd')");
        db.ExecuteSQL("CREATE TABLE u (uid INTEGER, tid INTEGER, note TEXT)");
        db.ExecuteSQL("INSERT INTO u VALUES (10, 1, 'x')");
        db.ExecuteSQL("INSERT INTO u VALUES (20, 7, NULL)");
        db.ExecuteSQL("INSERT INTO u VALUES (30, 3, 'y')");
        db.ExecuteSQL("INSERT INTO u VALUES (40, 9, 'z')");
        db.ExecuteSQL("CREATE TABLE v (vid INTEGER, uid INTEGER)");
        db.ExecuteSQL("INSERT INTO v VALUES (100, 10)");
        db.ExecuteSQL("INSERT INTO v VALUES (200, 30)");
        return db;
    }
}
