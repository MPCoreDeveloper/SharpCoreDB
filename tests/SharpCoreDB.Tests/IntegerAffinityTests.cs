// <copyright file="IntegerAffinityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using Xunit;

/// <summary>
/// Pins owner decision D3=B (plan 009): `INTEGER` keeps its Int32 default, but a value that does not fit must
/// fail with the actionable message — never be stored as 0 — on <b>both</b> the single-statement and the batch
/// path, and the opt-in that message names (`UseSqliteIntegerAffinity`) must actually work on the single-file
/// path (it was hardcoded off there, so the advice had no effect).
/// </summary>
public sealed class IntegerAffinityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public IntegerAffinityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_IntAffinity_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_IntAffinity_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private IDatabase CreateDirectoryDb()
    {
        var db = _factory.Create(_dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
        return db;
    }

    private static void AssertActionable(Action insert)
    {
        var ex = Assert.Throws<InvalidOperationException>(insert);
        Assert.Contains("exceeds the Int32 range", ex.Message);
        Assert.Contains("BIGINT", ex.Message);
        Assert.Contains("UseSqliteIntegerAffinity", ex.Message);
    }

    [Fact]
    public void SingleStatement_IntegerOverflow_ThrowsActionableMessage()
    {
        var db = CreateDirectoryDb();
        try
        {
            AssertActionable(() => db.ExecuteSQL("INSERT INTO t VALUES (1, 3000000000)"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void BatchInsert_IntegerOverflow_ThrowsInsteadOfStoringZero()
    {
        var db = CreateDirectoryDb();
        try
        {
            // Red before: the batch literal path stored 0 for a number too large for Int32.
            AssertActionable(() => db.ExecuteBatchSQL(new[] { "INSERT INTO t VALUES (1, 3000000000)" }));
            var rows = db.ExecuteQuery("SELECT v FROM t");
            Assert.Empty(rows);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void SingleFile_CreateTable_HonoursUseSqliteIntegerAffinity()
    {
        var options = DatabaseOptions.CreateSingleFileDefault();
        options.DatabaseConfig = new DatabaseConfig { UseSqliteIntegerAffinity = true };
        var db = _factory.CreateWithOptions(_scdbPath, "pw", options);
        try
        {
            db.ExecuteSQL("CREATE TABLE ticks (id INTEGER PRIMARY KEY, v INTEGER)");

            // Red before: the single-file DDL hardcoded the opt-in off, so INTEGER was Int32 and this threw.
            db.ExecuteSQL("INSERT INTO ticks VALUES (1, 3000000000)");

            var rows = db.ExecuteQuery("SELECT v FROM ticks WHERE id = 1");
            Assert.Single(rows);
            Assert.Equal(3000000000L, Convert.ToInt64(rows[0]["v"]));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
