// <copyright file="VectorIndexPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Vector;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.VectorSearch;
using Xunit;

/// <summary>
/// A real HNSW index — built by the shipped <c>SharpCoreDB.VectorSearch</c> package — survives a restart on both storage
/// layouts, and is refused once an insert has moved the vectors it was built from.
/// <para>
/// The optimizer is wrapped in a counting decorator that delegates every call to the real one, so the test sees the engine's
/// calls (<c>TrySerializeIndex</c>, <c>LoadIndex</c>) while the graph, the serializer and the query path stay the real
/// implementation. The engine's own half of this contract is pinned separately by
/// <see cref="VectorArtifactPersistenceTests"/>; this class proves the two halves fit.
/// </para>
/// </summary>
public sealed class VectorIndexPersistenceTests : IDisposable
{
    private readonly VectorIndexActivity _activity = new();
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VecPersist_{Guid.NewGuid():N}");

    public VectorIndexPersistenceTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new CountingVectorOptimizer(real, this._activity));

        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    public void Dispose()
    {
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

    [Theory]
    [MemberData(nameof(Modes))]
    public void Index_SurvivesRestart_WithoutARebuild(string mode)
    {
        var path = NewPath(mode);
        List<long> before;
        List<double> distancesBefore;

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING HNSW");
            (before, distancesBefore) = QueryNearest(first);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        Assert.Equal([1L, 2L], before);
        Assert.True(this._activity.Serializations > 0, "closing should have serialized the built index");
        Assert.Equal(1, this._activity.Builds);

        var second = _factory.Create(path, "pw");
        try
        {
            // Restored from the artifact: this session never ran CREATE VECTOR INDEX.
            Assert.Equal(1, this._activity.Loads);
            Assert.Equal(1, this._activity.Builds);

            var (after, distancesAfter) = QueryNearest(second);

            Assert.Equal(before, after);
            Assert.Equal(distancesBefore, distancesAfter);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void VectorInsert_DiscardsTheArtifact(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING HNSW");
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        Assert.True(this._activity.Serializations > 0);

        // The graph no longer describes the table, so closing must not leave it behind for the next open to trust.
        var second = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, this._activity.Loads);
            Assert.True(second.TryGetTable("docs", out var table));
            table.Insert(new Dictionary<string, object> { ["id"] = 9, ["embedding"] = new[] { 0.9f, 0.1f, 0.0f } });
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, this._activity.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DropIndex_LeavesNothingToRestore(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING HNSW");
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        var second = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, this._activity.Loads);
            second.ExecuteSQL("DROP INDEX vx_docs_embedding");
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(1, this._activity.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    private string NewPath(string mode) =>
        mode == "single-file" ? Path.Combine(_root, mode + ".scdb") : Path.Combine(_root, mode);

    /// <summary>Returns the two nearest ids and their distances for the query vector <c>[1,0,0]</c>.</summary>
    private static (List<long> Ids, List<double> Distances) QueryNearest(IDatabase database)
    {
        var rows = database.ExecuteQuery(
            "SELECT id, vec_distance_l2(embedding, '[1,0,0]') AS d FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 2");

        return
        (
            [.. rows.Select(row => Convert.ToInt64(row["id"]))],
            [.. rows.Select(row => Math.Round(Convert.ToDouble(row["d"]), 5))]
        );
    }

    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR)");
        Insert(database, 1, [1.0f, 0.0f, 0.0f]);
        Insert(database, 2, [0.6f, 0.8f, 0.0f]);
        Insert(database, 3, [0.0f, 0.0f, 1.0f]);
    }

    private static void Insert(IDatabase database, int id, float[] embedding)
    {
        Assert.True(database.TryGetTable("docs", out var table));
        table.Insert(new Dictionary<string, object> { ["id"] = id, ["embedding"] = embedding });
    }
}

/// <summary>The calls the engine made to the optimizer, shared across the per-database scoped instances.</summary>
internal sealed class VectorIndexActivity
{
    internal int Builds { get; set; }

    internal int Loads { get; set; }

    internal int Serializations { get; set; }
}

/// <summary>
/// Wraps the real optimizer so a test can see the engine's persistence calls, delegating everything else. The activity
/// record is shared with the scoped instances, because the engine scopes one optimizer per database.
/// </summary>
internal sealed class CountingVectorOptimizer : IVectorQueryOptimizer
{
    private readonly IVectorQueryOptimizer _inner;
    private readonly VectorIndexActivity _activity;

    internal CountingVectorOptimizer(IVectorQueryOptimizer inner, VectorIndexActivity? activity = null)
    {
        this._inner = inner;
        this._activity = activity ?? new VectorIndexActivity();
    }

    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
        this._inner.CanOptimize(tableName, columnName, distanceFunctionName, limit);

    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt) =>
        this._inner.ExecuteOptimized(table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt);

    public string GetExplainPlan(string tableName, string columnName) =>
        this._inner.GetExplainPlan(tableName, columnName);

    public void BuildIndex(ITable table, string tableName, string columnName, string indexType)
    {
        this._activity.Builds++;
        this._inner.BuildIndex(table, tableName, columnName, indexType);
    }

    public void DropIndex(string tableName, string columnName) =>
        this._inner.DropIndex(tableName, columnName);

    public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
        new CountingVectorOptimizer(this._inner.CreateScoped(databaseScope), this._activity);

    public byte[]? TrySerializeIndex(string tableName, string columnName)
    {
        var payload = this._inner.TrySerializeIndex(tableName, columnName);
        if (payload is not null)
        {
            this._activity.Serializations++;
        }

        return payload;
    }

    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact)
    {
        this._activity.Loads++;
        this._inner.LoadIndex(table, tableName, columnName, indexType, artifact);
    }

    public VectorIndexIdentity? DescribeEngine(string indexType) =>
        this._inner.DescribeEngine(indexType);
}
