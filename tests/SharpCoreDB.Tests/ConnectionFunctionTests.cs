// <copyright file="ConnectionFunctionTests.cs" company="MPCoreDeveloper">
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
/// <c>changes()</c>, <c>total_changes()</c> and <c>last_insert_rowid()</c> answer from the connection on every path,
/// not only in a SELECT without FROM. A select list holding one with a FROM returned every column of the scanned row
/// (the hidden row key included), and a WHERE testing one matched no row, because only the no-FROM path knew them.
/// </summary>
public sealed class ConnectionFunctionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public ConnectionFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_ConnFn_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_ConnFn_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_ChangesWithFrom_AnswersEachRow(bool singleFile)
    {
        using var db = Open(singleFile);

        var rows = db.ExecuteQuery("SELECT changes() AS v FROM t ORDER BY id");

        Assert.Equal([2L, 2L], rows.Select(static r => Long(Assert.Single(r).Value)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_TotalChangesWithFrom_AnswersAsWithoutFrom(bool singleFile)
    {
        using var db = Open(singleFile);
        var expected = Long(Assert.Single(Assert.Single(db.ExecuteQuery("SELECT total_changes() AS v"))).Value);

        var rows = db.ExecuteQuery("SELECT total_changes() AS v FROM t ORDER BY id");

        Assert.True(expected >= 4, $"two inserts and a two-row update, got {expected}");
        Assert.Equal([expected, expected], rows.Select(static r => Long(Assert.Single(r).Value)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_LastInsertRowIdWithFrom_ReturnsOnlyTheSelectList(bool singleFile)
    {
        using var db = Open(singleFile);

        var rows = db.ExecuteQuery("SELECT id, last_insert_rowid() AS r FROM t ORDER BY id");

        Assert.All(rows, static r => Assert.Equal(["id", "r"], r.Keys));
        Assert.Equal([2L, 2L], rows.Select(static r => Long(r["r"])));
    }

    [Fact]
    public void ExecuteQuery_UnaliasedCall_IsNamedAsWritten()
    {
        using var db = Open(singleFile: false);

        var row = Assert.Single(db.ExecuteQuery("SELECT last_insert_rowid() FROM t WHERE id = 1"));

        Assert.Equal(2L, Long(Assert.Single(row, static c => c.Key == "last_insert_rowid()").Value));
        Assert.Single(row);
    }

    [Theory]
    [InlineData("changes() = 2", new long[] { 1, 2 })]
    [InlineData("changes() IS NOT NULL", new long[] { 1, 2 })]
    [InlineData("last_insert_rowid() = id", new long[] { 2 })]
    [InlineData("total_changes() > 0", new long[] { 1, 2 })]
    public void ExecuteQuery_ConnectionFunctionInWhere_FiltersRows(string condition, long[] expected)
    {
        using var db = Open(singleFile: false);

        var rows = db.ExecuteQuery($"SELECT id FROM t WHERE {condition} ORDER BY id");

        Assert.Equal(expected, rows.Select(static r => Long(r["id"])));
    }

    [Fact]
    public void ExecuteQuery_AstPath_AnswersFromTheConnection()
    {
        using var db = Open(singleFile: false);

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT changes() AS c, last_insert_rowid() AS r FROM t WHERE id = 1 AND EXISTS (SELECT 1 FROM t)"));

        Assert.Equal(2L, Long(row["c"]));
        Assert.Equal(2L, Long(row["r"]));
    }

    [Fact]
    public void ExecuteQuery_WithoutFrom_StillAnswers()
    {
        using var db = Open(singleFile: false);

        var row = Assert.Single(db.ExecuteQuery("SELECT changes() AS c, last_insert_rowid() AS r"));

        Assert.Equal(2L, Long(row["c"]));
        Assert.Equal(2L, Long(row["r"]));
    }

    [Fact]
    public void ExecuteQuery_AfterAnotherChange_AnswersTheNewCount()
    {
        using var db = Open(singleFile: false);
        db.ExecuteSQL("UPDATE t SET x = 0 WHERE id = 1");

        var rows = db.ExecuteQuery("SELECT changes() AS v FROM t ORDER BY id");

        Assert.Equal([1L, 1L], rows.Select(static r => Long(Assert.Single(r).Value)));
    }

    private static long Long(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private DisposableDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, x REAL)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1.5)");
        db.ExecuteSQL("INSERT INTO t VALUES (2, -2.5)");
        db.ExecuteSQL("UPDATE t SET x = x + 1 WHERE id >= 1");
        return new DisposableDatabase(db);
    }

    /// <summary>Disposes the database at the end of a test, whatever its storage.</summary>
    private sealed class DisposableDatabase(IDatabase inner) : IDisposable
    {
        public List<Dictionary<string, object>> ExecuteQuery(string sql) => inner.ExecuteQuery(sql);

        public void ExecuteSQL(string sql) => inner.ExecuteSQL(sql);

        public void Dispose() => (inner as IDisposable)?.Dispose();
    }
}
