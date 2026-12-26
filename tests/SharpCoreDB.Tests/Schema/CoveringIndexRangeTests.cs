// <copyright file="CoveringIndexRangeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Covered range scans on a B-tree covering index (issue #932, phase 2): <c>SELECT c1 FROM t WHERE k BETWEEN …</c> on
/// <c>CREATE INDEX ix ON t (k) USING BTREE INCLUDE (c1, c2)</c> is answered from the index entries — measured with the
/// <c>CoveredIndexReads</c> / <c>IndexRowReads</c> counter pair — and the payload follows the writes.
/// </summary>
public sealed class CoveringIndexRangeTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CoveringRange_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CoveringIndexRangeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void CoveredRangeScan_AnswersFromTheIndex_WithoutReadingARow()
    {
        var db = CreateCoveredTable("covered");
        var table = TableOf(db, "t");

        var covered = db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35");

        Assert.Equal(2, covered.Count);
        Assert.Equal([200L, 300L], covered.Select(row => Convert.ToInt64(row["c1"])).ToArray());
        Assert.Equal(1, table.CoveredIndexReads);
        Assert.Equal(0, table.IndexRowReads);
    }

    [Fact]
    public void NonCoveredRangeProjection_ReadsTheRow_AndNeverThePayload()
    {
        var db = CreateCoveredTable("not_covered");
        var table = TableOf(db, "t");

        var rows = db.ExecuteQuery("SELECT note FROM t WHERE k BETWEEN 15 AND 35");

        Assert.Equal(2, rows.Count);
        Assert.Equal("b", Convert.ToString(rows[0]["note"]));
        Assert.Equal(0, table.CoveredIndexReads);
        Assert.True(table.IndexRowReads >= 1, "a projection outside the INCLUDE list reads the rows");
    }

    [Theory]
    [InlineData("k BETWEEN 15 AND 35")]
    [InlineData("k >= 15")]
    [InlineData("k > 15")]
    [InlineData("k <= 35")]
    [InlineData("k < 35")]
    public void CoveredRangeScan_MatchesTheRowRead_ForEveryRangeShape(string where)
    {
        var db = Open("directory", Path.Combine(_root, "shapes_" + Guid.NewGuid().ToString("N")));
        CreateTable(db);
        db.ExecuteSQL("CREATE INDEX ix_t_k ON t (k) USING BTREE INCLUDE (c1, c2)");

        var covered = db.ExecuteQuery($"SELECT c1 FROM t WHERE {where}");

        // The same statement without the covering index is the row-reading baseline.
        db.ExecuteSQL("DROP INDEX ix_t_k");
        var rowRead = db.ExecuteQuery($"SELECT c1 FROM t WHERE {where}");

        Assert.NotEmpty(covered);
        Assert.Equal(
            rowRead.Select(row => Convert.ToInt64(row["c1"])).ToArray(),
            covered.Select(row => Convert.ToInt64(row["c1"])).ToArray());
    }

    [Fact]
    public void CoveredRangeScan_WithOrderByOrDistinct_FallsBackToTheRowRead()
    {
        var db = CreateCoveredTable("order_distinct");
        var table = TableOf(db, "t");

        var ordered = db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35 ORDER BY c1 DESC");
        Assert.Equal([300L, 200L], ordered.Select(row => Convert.ToInt64(row["c1"])).ToArray());

        var distinct = db.ExecuteQuery("SELECT DISTINCT c1 FROM t WHERE k BETWEEN 15 AND 35");
        Assert.Equal(2, distinct.Count);

        Assert.Equal(0, table.CoveredIndexReads);
        Assert.True(table.IndexRowReads >= 1);
    }

    [Fact]
    public void CoveredRangeScan_SeesAnUpdateAndADelete()
    {
        var db = CreateCoveredTable("writes");

        db.ExecuteSQL("UPDATE t SET c1 = 999 WHERE k = 20");
        var updated = db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35");
        Assert.Equal([999L, 300L], updated.Select(row => Convert.ToInt64(row["c1"])).ToArray());

        db.ExecuteSQL("DELETE FROM t WHERE k = 20");
        var afterDelete = db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35");
        Assert.Equal([300L], afterDelete.Select(row => Convert.ToInt64(row["c1"])).ToArray());
    }

    [Fact]
    public void CoveredRangeScan_WorksAfterAReopen()
    {
        var path = Path.Combine(_root, "reopen");
        var db = Open("directory", path);
        CreateTable(db);
        db.ExecuteSQL("CREATE INDEX ix_t_k ON t (k) USING BTREE INCLUDE (c1, c2)");
        Assert.Equal(2, db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35").Count);
        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var reopened = Open("directory", path);
        var table = TableOf(reopened, "t");
        var rows = reopened.ExecuteQuery("SELECT c2 FROM t WHERE k BETWEEN 15 AND 35");

        Assert.Equal([2000L, 3000L], rows.Select(row => Convert.ToInt64(row["c2"])).ToArray());
        Assert.Equal(1, table.CoveredIndexReads);
        Assert.Equal(0, table.IndexRowReads);
    }

    [Fact]
    public void BTreeIndexWithoutIncludeColumns_NeverAnswersFromAPayload()
    {
        var db = Open("directory", Path.Combine(_root, "no_include"));
        CreateTable(db);
        db.ExecuteSQL("CREATE INDEX ix_t_k ON t (k) USING BTREE");
        var table = TableOf(db, "t");

        var rows = db.ExecuteQuery("SELECT c1 FROM t WHERE k BETWEEN 15 AND 35");

        Assert.Equal(2, rows.Count);
        Assert.Equal(0, table.CoveredIndexReads);
        Assert.True(table.IndexRowReads >= 1);
    }

    private IDatabase CreateCoveredTable(string name)
    {
        var db = Open("directory", Path.Combine(_root, name));
        CreateTable(db);
        db.ExecuteSQL("CREATE INDEX ix_t_k ON t (k) USING BTREE INCLUDE (c1, c2)");
        return db;
    }

    private static void CreateTable(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, k INTEGER, c1 INTEGER, c2 INTEGER, note TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, k, c1, c2, note) VALUES (1, 10, 100, 1000, 'a')");
        db.ExecuteSQL("INSERT INTO t (id, k, c1, c2, note) VALUES (2, 20, 200, 2000, 'b')");
        db.ExecuteSQL("INSERT INTO t (id, k, c1, c2, note) VALUES (3, 30, 300, 3000, 'c')");
        db.ExecuteSQL("INSERT INTO t (id, k, c1, c2, note) VALUES (4, 40, 400, 4000, 'd')");
    }

    private static Table TableOf(IDatabase db, string tableName)
    {
        Assert.True(db.TryGetTable(tableName, out var table), $"table {tableName} exists");
        return Assert.IsType<Table>(table);
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode switch
        {
            "single-file" => _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault()),
            "page-based" => _factory.Create(path, "pw", config: new DatabaseConfig { StorageEngineType = StorageEngineType.PageBased }),
            _ => _factory.Create(path, "pw"),
        };

        _opened.Add(db);
        return db;
    }
}
