// <copyright file="SingleFileBatchSchemaIsolationTests.cs" company="MPCoreDeveloper">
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
/// Regression test for a cross-database defect the wider suite surfaced: the single-file batch path kept a
/// <b>static</b> prepared-INSERT cache keyed by the table NAME only, so two databases whose tables share a
/// name but not a shape mapped each other's rows through the wrong column list — a valid
/// <c>INSERT INTO docs (name, age)</c> failed with "Column 'name' cannot be NULL" once another database's
/// <c>docs</c> shape had filled the cache. The key now carries the column signature (name + columns + types).
/// </summary>
public sealed class SingleFileBatchSchemaIsolationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _pathA;
    private readonly string _pathB;

    public SingleFileBatchSchemaIsolationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var root = Path.Combine(Path.GetTempPath(), $"SCDB_BatchShape_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _pathA = Path.Combine(root, "a.scdb");
        _pathB = Path.Combine(root, "b.scdb");
    }

    public void Dispose()
    {
        try
        {
            var dir = Path.GetDirectoryName(_pathA);
            if (dir is not null && Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }

    private IDatabase Open(string path) =>
        _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());

    [Fact]
    public void BatchInsert_OnTwoDatabasesWithSameTableNameDifferentShapes_MapsEachShape()
    {
        var a = Open(_pathA);
        var b = Open(_pathB);
        try
        {
            a.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT)");
            b.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, age INTEGER)");

            // A first, so the shared cache holds A's `docs` shape when B's batch is parsed.
            a.ExecuteBatchSQL(new[]
            {
                "INSERT INTO docs (id, body) VALUES (1, 'alpha')",
                "INSERT INTO docs (id, body) VALUES (2, 'beta')",
            });

            // Red before the shape-key fix: this mapped B's rows through A's columns and threw
            // "Column 'name' cannot be NULL".
            b.ExecuteBatchSQL(new[]
            {
                "INSERT INTO docs (name, age) VALUES ('Ann', 30)",
                "INSERT INTO docs (name, age) VALUES ('Bob', 40)",
            });

            var aRows = a.ExecuteQuery("SELECT id, body FROM docs ORDER BY id");
            Assert.Equal(2, aRows.Count);
            Assert.Equal("alpha", aRows[0]["body"] as string);
            Assert.Equal("beta", aRows[1]["body"] as string);

            var bRows = b.ExecuteQuery("SELECT name, age FROM docs ORDER BY name");
            Assert.Equal(2, bRows.Count);
            Assert.Equal("Ann", bRows[0]["name"] as string);
            Assert.Equal(30, Convert.ToInt32(bRows[0]["age"]));
            Assert.Equal("Bob", bRows[1]["name"] as string);
            Assert.Equal(40, Convert.ToInt32(bRows[1]["age"]));
        }
        finally
        {
            (a as IDisposable)?.Dispose();
            (b as IDisposable)?.Dispose();
        }
    }
}
