// <copyright file="ExecuteBatchPreparedTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Correctness tests for the prepared-batch API (<see cref="IDatabase.ExecuteBatchPrepared"/>): the
/// template is classified once and parameters are bound per row, so no statement is scanned/parsed per
/// row. The prepared path must produce exactly what the raw path produces, and must reject a template
/// whose SET/WHERE values are not parameters.
/// </summary>
public sealed class ExecuteBatchPreparedTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dbPath;

    public ExecuteBatchPreparedTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Prepared_{Guid.NewGuid():N}");
    }

    [Fact]
    public void ExecuteBatchPrepared_Update_AppliesEveryParameterSet()
    {
        var db = _factory.Create(_dbPath, "pwd");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL)");
        for (var i = 0; i < 100; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO docs (id, name, score) VALUES (@id, @name, @score)",
                new Dictionary<string, object?> { ["@id"] = i, ["@name"] = $"U{i}", ["@score"] = 0.0 });
        }

        var parameterSets = new List<Dictionary<string, object?>>(100);
        for (var i = 0; i < 100; i++)
        {
            parameterSets.Add(new Dictionary<string, object?> { ["@score"] = i * 2.0, ["@id"] = i });
        }

        var affected = db.ExecuteBatchPrepared("UPDATE docs SET score = @score WHERE id = @id", parameterSets);

        Assert.Equal(100, affected);
        for (var i = 0; i < 100; i++)
        {
            var row = db.ExecuteQuery("SELECT score FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = i });
            Assert.Single(row);
            Assert.Equal(i * 2.0, Convert.ToDouble(row[0]["score"]));
        }

        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void ExecuteBatchPrepared_Delete_RemovesEveryParameterSet()
    {
        var db = _factory.Create(_dbPath, "pwd");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL)");
        for (var i = 0; i < 100; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO docs (id, name, score) VALUES (@id, @name, @score)",
                new Dictionary<string, object?> { ["@id"] = i, ["@name"] = $"U{i}", ["@score"] = 0.0 });
        }

        var parameterSets = new List<Dictionary<string, object?>>(100);
        for (var i = 0; i < 100; i++)
        {
            parameterSets.Add(new Dictionary<string, object?> { ["@id"] = i });
        }

        var affected = db.ExecuteBatchPrepared("DELETE FROM docs WHERE id = @id", parameterSets);

        Assert.Equal(100, affected);
        Assert.Empty(db.ExecuteQuery("SELECT id FROM docs"));

        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void ExecuteBatchPrepared_Delete_OnIndexedColumn_ResolvesThroughHashIndex()
    {
        var db = _factory.Create(_dbPath, "pwd");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL)");
        db.ExecuteSQL("CREATE INDEX idx_docs_name ON docs (name)");
        for (var i = 0; i < 100; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO docs (id, name, score) VALUES (@id, @name, @score)",
                new Dictionary<string, object?> { ["@id"] = i, ["@name"] = $"U{i}", ["@score"] = 0.0 });
        }

        var parameterSets = new List<Dictionary<string, object?>>(100);
        for (var i = 0; i < 100; i++)
        {
            parameterSets.Add(new Dictionary<string, object?> { ["@name"] = $"U{i}" });
        }

        var affected = db.ExecuteBatchPrepared("DELETE FROM docs WHERE name = @name", parameterSets);

        Assert.Equal(100, affected);
        Assert.Empty(db.ExecuteQuery("SELECT id FROM docs"));

        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void ExecuteBatchPrepared_DeleteNonParameterTemplate_Throws()
    {
        var db = _factory.Create(_dbPath, "pwd");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v REAL)");
        db.ExecuteSQL("INSERT INTO t (id, v) VALUES (0, 1.0)");
        var parameterSets = new List<Dictionary<string, object?>> { new() { ["@id"] = 0 } };

        Assert.Throws<ArgumentException>(() => db.ExecuteBatchPrepared("DELETE FROM t WHERE id = 0", parameterSets));

        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void ExecuteBatchPrepared_NonParameterTemplate_Throws()
    {
        var db = _factory.Create(_dbPath, "pwd");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v REAL)");
        var parameterSets = new List<Dictionary<string, object?>> { new() { ["@v"] = 1.0, ["@id"] = 0 } };

        Assert.Throws<ArgumentException>(() => db.ExecuteBatchPrepared("UPDATE t SET v = 1.0 WHERE id = @id", parameterSets));

        (db as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dbPath))
            {
                Directory.Delete(_dbPath, true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }
}
