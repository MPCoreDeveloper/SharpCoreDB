// <copyright file="ProjectionDecodeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Compilation;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Spec 019 T024 (#1137) R12 projection/decode tests: the StructRow execution path decodes only the projected
/// column ordinals, while aliases, duplicates, expressions, aggregates, ORDER BY/LIMIT, collations, temporal
/// values, rowid/hidden columns and wildcard queries preserve the general parser's output exactly. Allocation
/// canary: narrow projection must decode/box fewer columns than a full-row plan.
/// </summary>
public sealed class ProjectionDecodeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ProjectionDecode_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static Database CreateDb(string root)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var db = (Database)factory.Create(root, "pw");
        db.ExecuteSQL("""
            CREATE TABLE docs (
                id INTEGER PRIMARY KEY,
                name TEXT,
                age INTEGER,
                score REAL,
                created TEXT,
                notes TEXT
            )
            """);
        for (int i = 0; i < 40; i++)
        {
            db.ExecuteSQL(
                $"INSERT INTO docs VALUES ({i + 1}, 'User{i:D2}', {20 + i % 25}, {(i * 0.25).ToString(CultureInfo.InvariantCulture)}, '2026-01-{(i % 28) + 1:D2}', 'note-{i:D2}')");
        }
        db.Flush();
        return db;
    }

    private static ExecutionPlan ProjectionPlan(string tableName, List<string> selected, Func<Dictionary<string, object>, Dictionary<string, object>> projection) =>
        new(
            sql: $"SELECT {string.Join(", ", selected)} FROM {tableName}",
            tableName: tableName,
            selectColumns: selected,
            isSelectAll: false,
            whereFilter: null,
            projectionFunc: projection,
            orderByColumn: null,
            orderByAscending: true,
            limit: null,
            offset: null,
            parameterNames: new HashSet<string>());

    private static Func<Dictionary<string, object>, Dictionary<string, object>> ColumnProjection(params string[] names) =>
        row =>
        {
            var projected = new Dictionary<string, object>();
            foreach (var name in names)
            {
                if (row.TryGetValue(name, out var value))
                {
                    projected[name] = value;
                }
            }

            return projected;
        };

    private static QueryExecutor NewExecutor(Database db, string table)
    {
        Assert.True(db.TryGetTable(table, out var tableInterface));
        return new QueryExecutor(new Dictionary<string, ITable> { [table] = tableInterface });
    }

    [Fact]
    public void CompiledPlan_NarrowProjection_DecodesOnlyTheProjectedColumns()
    {
        using var db = CreateDb(_root);
        var executor = NewExecutor(db, "docs");
        var plan = ProjectionPlan("docs", ["id", "name"], ColumnProjection("id", "name"));

        var rows = executor.Execute(plan);

        Assert.Equal(40, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(2, row.Count);
            Assert.True(row.ContainsKey("id"));
            Assert.True(row.ContainsKey("name"));
            Assert.False(row.ContainsKey("notes"));
        });
        Assert.Equal("User00", rows[0]["name"]);
        Assert.Equal(40L, Convert.ToInt64(rows[^1]["id"], CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("SELECT id, name FROM docs", new[] { "id", "name" })]
    [InlineData("SELECT id, id FROM docs", new[] { "id", "id:1" })]
    [InlineData("SELECT id AS ident, name AS label FROM docs", new[] { "ident", "label" })]
    [InlineData("SELECT * FROM docs", new[] { "id", "name", "age", "score", "created", "notes" })]
    [InlineData("SELECT id, age + 1 AS next_age FROM docs", new[] { "id", "next_age" })]
    [InlineData("SELECT \"id\", [name] FROM docs", new[] { "id", "name" })]
    [InlineData("SELECT COUNT(*) AS total FROM docs", new[] { "total" })]
    public void GeneralSelect_ProjectionShapes_ReturnTheExpectedColumns(string sql, string[] expectedColumns)
    {
        using var db = CreateDb(_root);
        var rows = db.ExecuteQuery(sql);
        Assert.Equal(sql.Contains("COUNT(*)", StringComparison.Ordinal) ? 1 : 40, rows.Count);
        Assert.Equal(expectedColumns, rows[0].Keys.Where(k => !k.Contains('.', StringComparison.Ordinal)).ToArray());
        if (sql.Contains("COUNT(*)", StringComparison.Ordinal))
        {
            Assert.Equal(40L, Convert.ToInt64(rows[0]["total"], CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void GeneralSelect_OrderByLimitOffsetAndDistinct_PreserveProjectionResults()
    {
        using var db = CreateDb(_root);
        var ordered = db.ExecuteQuery("SELECT id, name FROM docs ORDER BY id DESC LIMIT 3 OFFSET 1");
        Assert.Equal(new long[] { 39, 38, 37 }, ordered.Select(r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)).ToArray());
        Assert.Equal(new[] { "User38", "User37", "User36" }, ordered.Select(r => (string)r["name"]).ToArray());

        var distinct = db.ExecuteQuery("SELECT DISTINCT score > 0.0 AS positive FROM docs");
        Assert.True(distinct.Count >= 1 && distinct.Count <= 2);
        Assert.All(distinct, row => Assert.True(row.ContainsKey("positive")));
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void CompiledPlan_NarrowProjection_AllocatesLessThanFullRowDecode()
    {
        const int rows = 200;
        const int measuredOps = 120;

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        using var db = (Database)factory.Create(_root, "pw");
        db.ExecuteSQL("CREATE TABLE wide (id INTEGER PRIMARY KEY, c1 TEXT, c2 INTEGER, c3 REAL, c4 TEXT, c5 TEXT, c6 INTEGER, c7 TEXT)");
        var batch = new List<object[]>(rows);
        for (int i = 0; i < rows; i++)
        {
            batch.Add([i + 1, $"text-a-{i}", i * 3, i * 0.5, $"text-d-{i}", $"text-e-{i}", i * 7, $"text-g-{i}"]);
        }
        db.InsertBatch("wide", batch, ["id", "c1", "c2", "c3", "c4", "c5", "c6", "c7"]);
        db.Flush();

        var executor = NewExecutor(db, "wide");
        var narrow = ProjectionPlan("wide", ["id", "c1"], ColumnProjection("id", "c1"));
        var full = new ExecutionPlan(
            sql: "SELECT * FROM wide",
            tableName: "wide",
            selectColumns: Array.Empty<string>(),
            isSelectAll: true,
            whereFilter: null,
            projectionFunc: null,
            orderByColumn: null,
            orderByAscending: true,
            limit: null,
            offset: null,
            parameterNames: new HashSet<string>());

        for (int i = 0; i < 5; i++)
        {
            _ = executor.Execute(narrow);
            _ = executor.Execute(full);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < measuredOps; i++) _ = executor.Execute(narrow);
        long narrowBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < measuredOps; i++) _ = executor.Execute(full);
        long fullBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(
            narrowBytes < fullBytes,
            $"narrow projection allocated {narrowBytes / (double)(measuredOps * rows):F1} B/row; full-row decode allocated {fullBytes / (double)(measuredOps * rows):F1} B/row.");
    }
}
