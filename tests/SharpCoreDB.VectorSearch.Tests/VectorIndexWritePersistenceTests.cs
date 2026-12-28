// <copyright file="VectorIndexWritePersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #963, T027: a close after incremental writes re-serialises the <b>current</b> graph.
/// <para>
/// The fingerprint rule of issue #961 — a graph built from other vectors is discarded rather than trusted — keeps working
/// for the other side (a write the index never heard about, which is the case the existing
/// <c>VectorInsert_DiscardsTheArtifact</c> guards in <c>SharpCoreDB.Tests</c>). Here the write path <b>did</b> keep the
/// index in step, so the artifact it stores describes the rows the table holds now, and the next open restores it instead
/// of scanning.
/// </para>
/// </summary>
public sealed class VectorIndexWritePersistenceTests : IDisposable
{
    private const string CreateIndex = "CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VecWritePersist_{Guid.NewGuid():N}");
    private readonly VectorWriteActivity _activity = new();
    private readonly ServiceProvider _provider;

    /// <summary>Registers vector support behind the same recording decorator the consistency cases use.</summary>
    public VectorIndexWritePersistenceTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new VectorWriteRecordingOptimizer(real, _activity));

        _provider = services.BuildServiceProvider();
    }

    /// <summary>The two storage layouts, which persist the artifact in different places.</summary>
    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    /// <inheritdoc />
    public void Dispose()
    {
        _provider.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // A leaked temp directory must not fail the suite.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Close_AfterIncrementalWrites_PersistsAndRestoresTheCurrentGraph(string mode)
    {
        var path = mode == "single-file" ? Path.Combine(_root, "vec.scdb") : Path.Combine(_root, "vec");

        var first = _provider.GetRequiredService<DatabaseFactory>().Create(path, "pw", config: new DatabaseConfig());
        try
        {
            Seed(first);
            first.ExecuteSQL(CreateIndex);
            Assert.Equal(1, _activity.Builds);

            // Insert, update and delete after the build: each one is applied to the live graph, so the graph the close
            // serialises describes the table as it ends up.
            first.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (5, [1,0.4,0])");
            first.ExecuteSQL("UPDATE docs SET embedding = '[0.8,0.6,0]' WHERE id = 3");
            first.ExecuteSQL("DELETE FROM docs WHERE id = 2");
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        Assert.True(_activity.Serializations > 0, "closing after incremental writes must serialise the current graph");

        var second = _provider.GetRequiredService<DatabaseFactory>().Create(path, "pw", config: new DatabaseConfig());
        try
        {
            // Restored from the artifact this time — the writes kept it in step, so nothing was discarded.
            Assert.Equal(1, _activity.Loads);

            var rows = second.ExecuteQuery(
                "SELECT id, vec_distance_cosine(embedding, '[1,0,0]') AS distance FROM docs ORDER BY distance LIMIT 3",
                new Dictionary<string, object?>());

            // The ranking the table now has: id 1 (0.0), the row inserted after the build (0.07), the row the update
            // moved (0.2).
            Assert.Equal(
                [1L, 5L, 3L],
                [.. rows.Select(row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture))]);
            Assert.True(_activity.OptimizedAnswers >= 1, "the restored graph must answer, not the scan");
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }
    }

    /// <summary>Seeds the four documents whose pairwise cosine distances to <c>[1,0,0]</c> are distinct.</summary>
    /// <param name="database">The database to seed.</param>
    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR(3))");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (1, [1,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (2, [0,1,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (3, [0,0,1])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (4, [0.6,0.8,0])");
    }
}
