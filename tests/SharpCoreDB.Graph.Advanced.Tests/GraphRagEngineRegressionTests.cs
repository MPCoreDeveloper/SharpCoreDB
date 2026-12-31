// <copyright file="GraphRagEngineRegressionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph.Advanced.GraphRAG;
using SharpCoreDB.Graph.Advanced.SqlIntegration;
using Xunit;

namespace SharpCoreDB.Graph.Advanced.Tests;

/// <summary>
/// Regression tests for issues #1182 (dimension validation) and #1183 (idempotent initialization across reopen).
/// </summary>
public sealed class GraphRagEngineRegressionTests : IDisposable
{
    private readonly ServiceProvider _provider = new ServiceCollection().AddSharpCoreDB().BuildServiceProvider();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"graphrag-regression-{Guid.NewGuid():N}");

    [Fact]
    public async Task IndexEmbeddingsAsync_WithWrongDimensionBatch_ThrowsBeforePersistingAnyEmbedding()
    {
        await using var database = new Database(_provider, _directory, "pw123");
        database.ExecuteSQL("CREATE TABLE graph_edges (id INTEGER PRIMARY KEY, source INTEGER, target INTEGER)");
        var options = new GraphRagSqlOptions
        {
            GraphTableName = "graph_edges",
            EmbeddingTableName = "embeddings",
            EmbeddingDimensions = 4,
            UseVectorIndex = false,
        };
        var engine = new GraphRagEngine(database, "graph_edges", "embeddings", 4, options);
        await engine.InitializeAsync();

        var batch = new List<VectorSearchIntegration.NodeEmbedding>
        {
            new(1, new float[] { 1, 0, 0, 0 }),
            new(2, new float[] { 1, 0, 0 }),
        };

        Func<Task> act = () => engine.IndexEmbeddingsAsync(batch);

        await act.Should().ThrowAsync<ArgumentException>();
        var rows = database.ExecuteQuery("SELECT COUNT(*) FROM embeddings", []);
        Convert.ToInt64(rows[0].Values.First()).Should().Be(0);
    }

    [Fact]
    public async Task InitializeAsync_AfterReopen_IsIdempotentAndKeepsEmbeddingsUsable()
    {
        var options = new GraphRagSqlOptions
        {
            GraphTableName = "graph_edges",
            EmbeddingTableName = "embeddings",
            EmbeddingDimensions = 4,
            UseVectorIndex = false,
        };

        await using (var first = new Database(_provider, _directory, "pw123"))
        {
            first.ExecuteSQL("CREATE TABLE graph_edges (id INTEGER PRIMARY KEY, source INTEGER, target INTEGER)");
            var engine = new GraphRagEngine(first, "graph_edges", "embeddings", 4, options);
            await engine.InitializeAsync();
            await engine.IndexEmbeddingsAsync([new VectorSearchIntegration.NodeEmbedding(1, new float[] { 1, 0, 0, 0 })]);
        }

        await using var reopened = new Database(_provider, _directory, "pw123");
        var reopenedEngine = new GraphRagEngine(reopened, "graph_edges", "embeddings", 4, options);

        Func<Task> reinitialize = () => reopenedEngine.InitializeAsync();
        await reinitialize.Should().NotThrowAsync();
        VectorSearchIntegration.ValidateVectorTable(reopened, "embeddings").Should().BeTrue();
        var rows = reopened.ExecuteQuery("SELECT COUNT(*) FROM embeddings", []);
        Convert.ToInt64(rows[0].Values.First()).Should().Be(1);
    }

    public void Dispose()
    {
        _provider.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
