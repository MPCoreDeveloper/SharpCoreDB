// <copyright file="VectorArtifactPersistenceTests.cs" company="MPCoreDeveloper">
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
using Xunit;

/// <summary>
/// The engine persists a built vector index, restores it on the next open, and refuses an artifact whose vectors changed.
/// <para>
/// The optimizer is a recording fake: it is the seam the engine actually talks to (<c>BuildIndex</c>,
/// <c>TrySerializeIndex</c>, <c>LoadIndex</c>), so this pins the engine's half of the contract — where the artifact lives,
/// whether it is restored, and whether the query reaches the optimizer — without depending on a real graph build.
/// Whether HNSW's own serializer round-trips is the package's test, not this one.
/// </para>
/// </summary>
public sealed class VectorArtifactPersistenceTests : IDisposable
{
    private readonly RecordingVectorOptimizer _optimizer = new();
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VecArtifact_{Guid.NewGuid():N}");

    public VectorArtifactPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddSingleton<IVectorQueryOptimizer>(this._optimizer);

        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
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
    public void BuiltIndex_IsPersisted_AndRestoredOnTheNextOpen(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING HNSW");

            Assert.Contains(("docs", "embedding", "HNSW"), this._optimizer.Builds);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        Assert.True(this._optimizer.SerializeCalls > 0, "closing should ask the optimizer for the index artifact");

        var second = _factory.Create(path, "pw");
        try
        {
            var load = Assert.Single(this._optimizer.Loads);
            Assert.Equal(("docs", "embedding", "HNSW"), (load.Table, load.Column, load.Type));
            Assert.Equal(RecordingVectorOptimizer.ArtifactMarker, load.Artifact);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        // The restored index answers the query — that is the whole point of persisting it. The fake answers with one
        // sentinel row, so the row count and id show the optimizer's answer was used instead of a scan.
        var third = _factory.Create(path, "pw");
        try
        {
            var rows = third.ExecuteQuery("SELECT id FROM docs ORDER BY vec_distance_l2(embedding, '[1,0,0]') LIMIT 2");
            var row = Assert.Single(rows);
            Assert.Equal(RecordingVectorOptimizer.SentinelId, Convert.ToInt64(row["id"]));
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ArtifactBuiltFromOtherVectors_IsRefused(string mode)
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

        // A new row changes the vectors the index was built from, so the stored graph is no longer true.
        var second = _factory.Create(path, "pw");
        try
        {
            Insert(second, 4, [0.5f, 0.5f, 0.5f]);
            Assert.Single(this._optimizer.Loads);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        this._optimizer.Loads.Clear();

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Empty(this._optimizer.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void DroppedIndex_ClearsItsArtifact_SoNothingIsRestoredFromIt()
    {
        var path = NewPath("directory");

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

        var artifactPath = Path.Combine(path, "vec_docs_embedding.bin");
        Assert.True(File.Exists(artifactPath), "the built index should have been persisted beside the database");
        var sizeWithIndex = new FileInfo(artifactPath).Length;
        Assert.True(sizeWithIndex > 0);

        var second = _factory.Create(path, "pw");
        try
        {
            second.ExecuteSQL("DROP INDEX vx_docs_embedding");
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        // IStorage has no delete, so "gone" is the empty marker. The cleanup pass now writes the markers of the
        // artifacts this handle knows about instead of listing the database directory, so the artifact of a dropped
        // index still has to end up empty — pinned here because that loop was rewritten.
        Assert.True(
            new FileInfo(artifactPath).Length < sizeWithIndex,
            $"expected the dropped index's artifact to be cleared (was {sizeWithIndex} bytes)");

        this._optimizer.Loads.Clear();

        var third = _factory.Create(path, "pw");
        try
        {
            Assert.Empty(this._optimizer.Loads);
        }
        finally
        {
            (third as IDisposable)?.Dispose();
        }
    }

    private string NewPath(string mode) =>
        mode == "single-file" ? Path.Combine(_root, mode + ".scdb") : Path.Combine(_root, mode);

    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR)");
        Insert(database, 1, [1.0f, 0.0f, 0.0f]);
        Insert(database, 2, [0.0f, 1.0f, 0.0f]);
        Insert(database, 3, [0.0f, 0.0f, 1.0f]);
    }

    private static void Insert(IDatabase database, int id, float[] embedding)
    {
        Assert.True(database.TryGetTable("docs", out var table));
        table.Insert(new Dictionary<string, object> { ["id"] = id, ["embedding"] = embedding });
    }
}

/// <summary>
/// A recording stand-in for the vector-search optimizer: it builds no graph, but remembers every call the engine makes and
/// answers a vector query with rows carrying a marker, so a test can see the engine's side of the contract.
/// </summary>
internal sealed class RecordingVectorOptimizer : IVectorQueryOptimizer
{
    internal const long SentinelId = 424242;

    internal static readonly byte[] ArtifactMarker = "FAKE-INDEX"u8.ToArray();

    private readonly HashSet<string> _indexed = new(StringComparer.OrdinalIgnoreCase);

    internal List<(string Table, string Column, string Type)> Builds { get; } = [];

    internal List<(string Table, string Column, string Type, byte[] Artifact)> Loads { get; } = [];

    internal int SerializeCalls { get; private set; }

    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
        limit > 0 && this._indexed.Contains($"{tableName}:{columnName}");

    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt) =>
        [
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = SentinelId,
                ["distance"] = 0.0,
            },
        ];

    public string GetExplainPlan(string tableName, string columnName) => nameof(RecordingVectorOptimizer);

    public void BuildIndex(ITable table, string tableName, string columnName, string indexType)
    {
        this.Builds.Add((tableName, columnName, indexType));
        this._indexed.Add($"{tableName}:{columnName}");
    }

    public void DropIndex(string tableName, string columnName) =>
        this._indexed.Remove($"{tableName}:{columnName}");

    /// <summary>The engine scopes an optimizer per database; the fake is one instance, so the test sees every call.</summary>
    public IVectorQueryOptimizer CreateScoped(string databaseScope) => this;

    public byte[]? TrySerializeIndex(string tableName, string columnName)
    {
        this.SerializeCalls++;
        return this._indexed.Contains($"{tableName}:{columnName}") ? [.. ArtifactMarker] : null;
    }

    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact)
    {
        this.Loads.Add((tableName, columnName, indexType, artifact));
        this._indexed.Add($"{tableName}:{columnName}");
    }
}
