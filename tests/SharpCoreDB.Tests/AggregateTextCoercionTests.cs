// <copyright file="AggregateTextCoercionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using Xunit;

/// <summary>
/// SUM/AVG/TOTAL over text, as SQLite computes them: a non-numeric value is read by its numeric prefix (<c>'12abc'</c>
/// is 12, <c>'abc'</c> is 0), text that parses fully as an integer keeps SUM an integer, and anything else makes the
/// result a real. SUM over a text column threw a FormatException before. Every expected result is SQLite 3.49's.
/// </summary>
public sealed class AggregateTextCoercionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AggregateTextCoercionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggText_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggText_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static double Real(IDatabase db, string sql)
        => Convert.ToDouble(Assert.Single(Assert.Single(db.ExecuteQuery(sql)).Values), CultureInfo.InvariantCulture);

    private static string Text(IDatabase db, string sql)
        => Convert.ToString(Assert.Single(Assert.Single(db.ExecuteQuery(sql)).Values), CultureInfo.InvariantCulture) ?? string.Empty;

    private void OnBoth(Action<IDatabase> action, params string[] setup)
    {
        IDatabase? dir = null;
        IDatabase? scdb = null;
        try
        {
            dir = _factory.Create(_dirPath, "pw");
            scdb = _factory.Create(_scdbPath, "pw");
            foreach (var stmt in setup)
            {
                dir.ExecuteSQL(stmt);
                scdb.ExecuteSQL(stmt);
            }

            action(dir);
            action(scdb);
        }
        finally
        {
            (dir as IDisposable)?.Dispose();
            (scdb as IDisposable)?.Dispose();
        }
    }

    private static readonly string[] NumericSetup =
    [
        "CREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)",
        "INSERT INTO a VALUES (1, 'x', 1)",
        "INSERT INTO a VALUES (2, 'y', 2)",
        "INSERT INTO a VALUES (3, 'z', 3)",
    ];

    [Fact]
    public void SumAvgTotal_OverNonNumericText_IsZeroReal()
    {
        OnBoth(db =>
        {
            Assert.Equal("real", Text(db, "SELECT typeof(sum(name)) AS t FROM a"));
            Assert.Equal(0d, Real(db, "SELECT sum(name) AS s FROM a"));
            Assert.Equal(0d, Real(db, "SELECT avg(name) AS s FROM a"));
            Assert.Equal(0d, Real(db, "SELECT total(name) AS s FROM a"));
        }, NumericSetup);
    }

    [Fact]
    public void SumAvgTotal_OverIntegerColumn_KeepSqliteTypes()
    {
        OnBoth(db =>
        {
            Assert.Equal("integer", Text(db, "SELECT typeof(sum(n)) AS t FROM a"));
            Assert.Equal(6d, Real(db, "SELECT sum(n) AS s FROM a"));
            Assert.Equal("real", Text(db, "SELECT typeof(avg(n)) AS t FROM a"));
            Assert.Equal(2d, Real(db, "SELECT avg(n) AS s FROM a"));
            Assert.Equal("real", Text(db, "SELECT typeof(total(n)) AS t FROM a"));
            Assert.Equal(6d, Real(db, "SELECT total(n) AS s FROM a"));
        }, NumericSetup);
    }

    [Fact]
    public void SumAvgTotal_OverTextWithNumericPrefix_ReadsThePrefix()
    {
        OnBoth(db =>
        {
            Assert.Equal("real", Text(db, "SELECT typeof(sum(s)) AS t FROM t"));
            Assert.Equal(17.5d, Real(db, "SELECT sum(s) AS x FROM t"));
            Assert.Equal(4.375d, Real(db, "SELECT avg(s) AS x FROM t"));
            Assert.Equal(17.5d, Real(db, "SELECT total(s) AS x FROM t"));
        },
        "CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)",
        "INSERT INTO t VALUES (1, '12abc')",
        "INSERT INTO t VALUES (2, ' 3.5 ')",
        "INSERT INTO t VALUES (3, '2')",
        "INSERT INTO t VALUES (4, 'abc')");
    }

    [Fact]
    public void Sum_OverIntegerText_StaysInteger()
    {
        OnBoth(db =>
        {
            Assert.Equal("integer", Text(db, "SELECT typeof(sum(s)) AS t FROM t"));
            Assert.Equal(5d, Real(db, "SELECT sum(s) AS x FROM t"));
            Assert.Equal(2.5d, Real(db, "SELECT avg(s) AS x FROM t"));
        },
        "CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)",
        "INSERT INTO t VALUES (1, '2')",
        "INSERT INTO t VALUES (2, '3')");
    }

    [Fact]
    public void Sum_OverDecimalText_IsReal()
    {
        OnBoth(db =>
        {
            Assert.Equal("real", Text(db, "SELECT typeof(sum(s)) AS t FROM t"));
            Assert.Equal(2d, Real(db, "SELECT sum(s) AS x FROM t"));
        },
        "CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT)",
        "INSERT INTO t VALUES (1, '2.0')");
    }
}
