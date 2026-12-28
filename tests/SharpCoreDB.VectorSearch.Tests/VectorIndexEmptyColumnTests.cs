// <copyright file="VectorIndexEmptyColumnTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #1056 finding 2 — an index created on an empty <c>VECTOR(n)</c> column was built for the 1536-dimension
/// guess instead of the dimension the DDL declared.
/// <para>
/// <c>CREATE VECTOR INDEX</c> over a column with no rows detected its dimensionality from the data, found none, and
/// fell back to 1536 (the OpenAI embedding size). The rows inserted afterwards were stored as <c>Single[3]</c> while
/// the HNSW graph required 1536, so the first <c>ORDER BY vec_distance_*(embedding, …) LIMIT k</c> died with
/// <c>ArgumentException: Query vector has 3 dimensions, index requires 1536</c> — long after the DDL that caused it.
/// The declared dimension is the answer; 1536 is only the fallback for a column declared without one.
/// </para>
/// </summary>
public sealed class VectorIndexEmptyColumnTests : IDisposable
{
    /// <summary>The dimension a build falls back to when nothing declares one (the OpenAI embedding size).</summary>
    private const int DefaultDimensions = 1536;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_VectorEmptyCol_{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private IDatabase? _database;

    /// <summary>Registers vector support exactly as a host application would.</summary>
    public VectorIndexEmptyColumnTests()
    {
        _provider = new ServiceCollection()
            .AddSharpCoreDB()
            .AddVectorSupport()
            .BuildServiceProvider();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        (_database as IDisposable)?.Dispose();
        _provider.Dispose();

        try
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }
        }
        catch (IOException)
        {
            // A leaked temp directory must not fail the suite.
        }
    }

    [Fact]
    public void CreateVectorIndexOnAnEmptyVector3Column_ThenInsert_ThenOrderBy_ReturnsTheNearestRowsInOrder()
    {
        var db = Open();
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, embedding VECTOR(3))");
        db.ExecuteSQL("CREATE VECTOR INDEX ix_t_embedding ON t (embedding) USING HNSW");

        // The rows arrive after the index was built — the sequence the issue reports.
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('a', '[1,0,0]')");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('b', '[0,1,0]')");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('c', '[0.7071,0.7071,0]')");

        // Cosine distance to [1,0,0]: a = 0, c = 0.2929…, b = 1. No ArgumentException, and the order is the metric's.
        var rows = db.ExecuteQuery(
            "SELECT id FROM t ORDER BY vec_distance_cosine(embedding, '[1,0,0]') LIMIT 3");

        Assert.Equal(["a", "c", "b"], rows.Select(row => Convert.ToString(row["id"])).ToArray());
    }

    [Fact]
    public void BuildIndex_OnEmptyColumnDeclaredVector3_BuildsAThreeDimensionalIndex()
    {
        var table = new FakeVectorTable(dimensions: 3, rowCount: 0)
        {
            DeclaredColumnTypes = new() { ["embedding"] = "VECTOR(3)" },
        };
        using var manager = new VectorIndexManager(new VectorSearchOptions());

        var index = manager.BuildIndex(table, "t", "embedding", VectorIndexType.Hnsw);

        Assert.Equal(3, index.Dimensions);
        Assert.Equal(0, index.Count);
    }

    [Fact]
    public void BuildIndex_OnEmptyColumnDeclaredWithoutADimension_KeepsThe1536Fallback()
    {
        var table = new FakeVectorTable(dimensions: 4, rowCount: 0)
        {
            DeclaredColumnTypes = new() { ["embedding"] = "VECTOR" },
        };
        using var manager = new VectorIndexManager(new VectorSearchOptions());

        var index = manager.BuildIndex(table, "t", "embedding", VectorIndexType.Flat);

        Assert.Equal(DefaultDimensions, index.Dimensions);
    }

    [Fact]
    public void BuildIndex_OnEmptyColumnWithNoDeclaration_KeepsThe1536Fallback()
    {
        var table = new FakeVectorTable(dimensions: 4, rowCount: 0);
        using var manager = new VectorIndexManager(new VectorSearchOptions());

        var index = manager.BuildIndex(table, "t", "embedding", VectorIndexType.Hnsw);

        Assert.Equal(DefaultDimensions, index.Dimensions);
    }

    [Fact]
    public void BuildIndex_WithRows_PrefersTheDataOverTheDeclaration()
    {
        // The index must match the vectors a query will actually be compared against: rows win, so an index built over
        // existing data keeps the dimensionality that data has.
        var table = new FakeVectorTable(dimensions: 4, rowCount: 5)
        {
            DeclaredColumnTypes = new() { ["embedding"] = "VECTOR(3)" },
        };
        using var manager = new VectorIndexManager(new VectorSearchOptions());

        var index = manager.BuildIndex(table, "t", "embedding", VectorIndexType.Hnsw);

        Assert.Equal(4, index.Dimensions);
    }

    /// <summary>Opens the database through the DI factory, as the issue's reproduction does.</summary>
    /// <returns>The open database; the test class disposes it.</returns>
    private IDatabase Open()
    {
        if (_database is not null)
        {
            return _database;
        }

        var factory = _provider.GetRequiredService<DatabaseFactory>();
        _database = factory.Create(_path, "pw", isReadOnly: false, config: new DatabaseConfig());
        return _database;
    }
}
