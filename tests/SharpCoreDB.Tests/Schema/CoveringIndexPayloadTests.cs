// <copyright file="CoveringIndexPayloadTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Covering index payload and covered point reads (issue #932). A declared index with <c>INCLUDE</c> columns carries
/// the included values in its index entry, so a covered point lookup answers without reading the row — measured with the
/// <c>CoveredIndexReads</c> / <c>IndexRowReads</c> counter pair — and the payload follows every write.
/// </summary>
public sealed class CoveringIndexPayloadTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Covering_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CoveringIndexPayloadTests()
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
    public void CoveredPointLookup_AnswersFromTheIndex_WithoutReadingARow()
    {
        var db = CreateCoveredTable("covered");
        var table = TableOf(db, "t");

        var covered = db.ExecuteQuery("SELECT classification1 FROM t WHERE id = 7");

        Assert.Equal(10L, Convert.ToInt64(Assert.Single(covered)["classification1"]));
        Assert.Equal(1, table.CoveredIndexReads);
        Assert.Equal(0, table.IndexRowReads);

        // The key column itself is covered too, and answers the same value the row read does.
        var key = db.ExecuteQuery("SELECT id FROM t WHERE id = 7");
        var keyRow = Assert.Single(key);
        var keyValue = keyRow["id"];
        Assert.Equal(7L, Convert.ToInt64(keyValue));
        Assert.Equal(2, table.CoveredIndexReads);
        Assert.Equal(0, table.IndexRowReads);
    }

    [Fact]
    public void NonCoveredProjection_ReadsTheRow_AndNeverThePayload()
    {
        var db = CreateCoveredTable("not_covered");
        var table = TableOf(db, "t");

        var rows = db.ExecuteQuery("SELECT name FROM t WHERE id = 7");

        Assert.Equal("seven", Convert.ToString(Assert.Single(rows)["name"]));
        Assert.Equal(0, table.CoveredIndexReads);
        Assert.True(table.IndexRowReads >= 1, "a projection outside the INCLUDE list reads the row");
    }

    [Fact]
    public void CoveredPointLookup_ReturnsTheIncludedTypedValues()
    {
        var path = Path.Combine(_root, "types");
        var db = Open("directory", path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, tag TEXT, qty INTEGER, price TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, tag, qty, price) VALUES (1, 'a', 42, '12.50')");
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_t_id_include ON t (id) INCLUDE (tag, qty, price)");

        var qty = db.ExecuteQuery("SELECT qty FROM t WHERE id = 1");
        Assert.Equal(42L, Convert.ToInt64(Assert.Single(qty)["qty"]));

        var tag = db.ExecuteQuery("SELECT tag FROM t WHERE id = 1");
        Assert.Equal("a", Convert.ToString(Assert.Single(tag)["tag"]));

        var price = db.ExecuteQuery("SELECT price FROM t WHERE id = 1");
        Assert.Equal("12.50", Convert.ToString(Assert.Single(price)["price"]));
    }

    [Fact]
    public void CoveredPointLookup_SeesAnUpdateAndADelete()
    {
        var db = CreateCoveredTable("writes");

        db.ExecuteSQL("UPDATE t SET classification1 = 99 WHERE id = 7");
        var updated = db.ExecuteQuery("SELECT classification1 FROM t WHERE id = 7");
        Assert.Equal(99L, Convert.ToInt64(Assert.Single(updated)["classification1"]));

        db.ExecuteSQL("DELETE FROM t WHERE id = 7");
        Assert.Empty(db.ExecuteQuery("SELECT classification1 FROM t WHERE id = 7"));
    }

    [Fact]
    public void CoveredPointLookup_FollowsABatchInsertAndAReopen()
    {
        var path = Path.Combine(_root, "reopen");
        var db = Open("directory", path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER)");
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_t_id_include ON t (id) INCLUDE (classification1, classification2)");
        db.ExecuteSQL("INSERT INTO t (id, name, classification1, classification2) VALUES (1, 'one', 10, 20), (2, 'two', 11, 21)");

        Assert.Equal(11L, Convert.ToInt64(Assert.Single(db.ExecuteQuery("SELECT classification1 FROM t WHERE id = 2"))["classification1"]));
        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var reopened = Open("directory", path);
        var table = TableOf(reopened, "t");
        var rows = reopened.ExecuteQuery("SELECT classification2 FROM t WHERE id = 2");

        Assert.Equal(21L, Convert.ToInt64(Assert.Single(rows)["classification2"]));
        Assert.Equal(1, table.CoveredIndexReads);
        Assert.Equal(0, table.IndexRowReads);
    }

    [Fact]
    public void IndexWithoutIncludeColumns_NeverAnswersFromAPayload()
    {
        var path = Path.Combine(_root, "no_include");
        var db = Open("directory", path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, name, classification1) VALUES (7, 'seven', 10)");
        db.ExecuteSQL("CREATE INDEX ix_t_id ON t (id)");
        var table = TableOf(db, "t");

        var rows = db.ExecuteQuery("SELECT classification1 FROM t WHERE id = 7");

        Assert.Equal(10L, Convert.ToInt64(Assert.Single(rows)["classification1"]));
        Assert.Equal(0, table.CoveredIndexReads);
        Assert.True(table.IndexRowReads >= 1);
    }

    private IDatabase CreateCoveredTable(string name)
    {
        var db = Open("directory", Path.Combine(_root, name));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, name, classification1, classification2) VALUES (7, 'seven', 10, 20)");
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_t_id_include ON t (id) INCLUDE (classification1, classification2)");
        return db;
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
