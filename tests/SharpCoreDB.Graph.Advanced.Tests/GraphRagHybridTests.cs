#nullable enable

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph.Advanced.GraphRAG;
using Xunit;

namespace SharpCoreDB.Graph.Advanced.Tests;

/// <summary>
/// M5 — GraphRAG retrieval can now fuse its semantic leg with a lexical leg over each node's content,
/// by rank (never by raw value), with the fusion balance exposed as <c>FusionAlpha</c>. The vector-only
/// path is unchanged and remains the default.
/// </summary>
public class GraphRagHybridTests : IDisposable
{
    private readonly Database _database;
    private readonly string _table = "hybrid_embeddings";
    private bool _disposed;

    public GraphRagHybridTests()
    {
        var services = new ServiceCollection().AddSharpCoreDB().BuildServiceProvider();
        _database = new Database(
            services,
            Path.Combine(Path.GetTempPath(), $"graphrag_hybrid_{Guid.NewGuid()}"),
            "test_password",
            isReadOnly: false);

        _database.ExecuteSQL($"CREATE TABLE {_table} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(3))");
        _database.ExecuteSQL($"INSERT INTO {_table} (node_id, content, embedding) VALUES (1, 'boston tea destroyed', [1,0,0])");
        _database.ExecuteSQL($"INSERT INTO {_table} (node_id, content, embedding) VALUES (2, 'a travel narrative', [0,1,0])");
        _database.ExecuteSQL($"INSERT INTO {_table} (node_id, content, embedding) VALUES (3, 'boston harbour at dawn', [0,0,1])");
    }

    [Fact]
    public async Task HybridSearch_PromotesTheNodeBothLegsAgreeOn()
    {
        var results = await VectorSearchIntegration.HybridSemanticSimilaritySearchAsync(
            _database,
            _table,
            [1f, 0f, 0f],
            new GraphRagHybridOptions { Query = "boston tea" },
            topK: 3);

        results.Should().NotBeEmpty();
        results[0].nodeId.Should().Be(1u);
    }

    [Fact]
    public async Task HybridSearch_WithAlphaOne_IsLexicalOnly()
    {
        var results = await VectorSearchIntegration.HybridSemanticSimilaritySearchAsync(
            _database,
            _table,
            [1f, 0f, 0f],
            new GraphRagHybridOptions { Query = "boston tea", FusionAlpha = 1.0 },
            topK: 3);

        // Only the two nodes whose content holds a query term are eligible.
        results.Should().HaveCount(2);
        results.Select(hit => hit.nodeId).Should().BeEquivalentTo(new[] { 1u, 3u });
        results[0].nodeId.Should().Be(1u, "node 1 holds both terms");
    }

    [Fact]
    public async Task HybridSearch_WithAlphaZero_MatchesTheVectorOnlySearch()
    {
        float[] query = [0f, 1f, 0f];

        var vectorOnly = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, _table, query, topK: 3);
        var fused = await VectorSearchIntegration.HybridSemanticSimilaritySearchAsync(
            _database,
            _table,
            query,
            new GraphRagHybridOptions { Query = "boston tea", FusionAlpha = 0.0 },
            topK: 3);

        fused.Select(hit => hit.nodeId).Should().Equal(vectorOnly.Select(hit => hit.nodeId));
    }

    [Fact]
    public async Task HybridSearch_RejectsAnAlphaOutsideTheRange()
    {
        var act = async () => await VectorSearchIntegration.HybridSemanticSimilaritySearchAsync(
            _database,
            _table,
            [1f, 0f, 0f],
            new GraphRagHybridOptions { Query = "boston", FusionAlpha = 1.5 });

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _database.Dispose();
    }
}
