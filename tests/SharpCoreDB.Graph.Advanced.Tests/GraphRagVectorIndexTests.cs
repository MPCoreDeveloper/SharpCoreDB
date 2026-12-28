#nullable enable

using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph.Advanced.GraphRAG;
using SharpCoreDB.Graph.Advanced.SqlIntegration;
using SharpCoreDB.VectorSearch;
using Xunit;

namespace SharpCoreDB.Graph.Advanced.Tests;

/// <summary>
/// Issue #964 (epic DiskANN E6, spec 016 G8/US6, tasks T035–T038): GraphRAG's semantic leg used to be an O(N) cosine
/// scan over a process-wide cache or the whole embedding table, and the table it declared carried a plain index — which
/// cannot answer a similarity query at all. The table now declares
/// <c>CREATE VECTOR INDEX … USING HNSW|DISKANN|FLAT</c>, and <c>SemanticSimilaritySearchAsync</c> answers from that
/// index when <see cref="GraphRagSqlOptions.UseVectorIndex"/> is set. The opt-in is off by default, so every answer
/// that existed before this change stays byte-identical.
/// </summary>
public class GraphRagVectorIndexTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly Database _database;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"graphrag_vectorindex_{Guid.NewGuid()}");
    private bool _disposed;

    /// <summary>Registers vector support exactly as a host that wants a live index would.</summary>
    public GraphRagVectorIndexTests()
    {
        _provider = new ServiceCollection().AddSharpCoreDB().AddVectorSupport().BuildServiceProvider();
        _database = new Database(_provider, _path, "test_password", isReadOnly: false);
    }

    /// <summary>
    /// T035: the opt-in is off by default — <see cref="GraphRagSqlOptions.UseVectorIndex"/> must be
    /// <see langword="false"/>, because no existing answer may move without the caller asking.
    /// </summary>
    [Fact]
    public void UseVectorIndex_DefaultsToFalse()
    {
        new GraphRagSqlOptions().UseVectorIndex.Should().BeFalse();
    }

    /// <summary>
    /// T036: the embedding table declares the vector index kind the caller asks for, not only HNSW —
    /// <c>USING DISKANN</c> when the DiskANN graph is wanted.
    /// </summary>
    [Fact]
    public async Task CreateEmbeddingTableAsync_WithDiskAnn_DeclaresTheDiskAnnVectorIndex()
    {
        const string table = "rag_diskann_embeddings";

        await VectorSearchIntegration.CreateEmbeddingTableAsync(
            _database, table, 3, VectorIndexType.DiskAnn);

        DeclaredIndexType(table, $"idx_{table}_embedding").Should().Be("DISKANN");
    }

    /// <summary>
    /// T036: the semantic leg answers from the declared index and not from the process-wide embedding cache. The cache
    /// is only refreshed by <c>InsertEmbeddingsAsync</c>, so a row inserted afterwards is invisible to it: the default
    /// (opt-out) answer cannot see node 3, the opt-in answer can. That difference is the whole point of the route.
    /// </summary>
    [Fact]
    public async Task SemanticSimilaritySearchAsync_WithOptIn_AnswersFromTheDeclaredIndexNotTheProcessCache()
    {
        const string table = "rag_cache_vs_index";
        _database.ExecuteSQL(
            $"CREATE TABLE {table} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(3))");

        // Nodes 1 and 2 go through the GraphRAG API, which is what fills the process cache.
        await VectorSearchIntegration.InsertEmbeddingsAsync(
            _database,
            table,
            [
                new VectorSearchIntegration.NodeEmbedding(1, [1f, 0f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(2, [0f, 1f, 0f]),
            ]);

        // Node 3 is only in the table: the cache still holds the two embeddings above.
        _database.ExecuteSQL(
            $"INSERT INTO {table} (node_id, content, embedding) VALUES (3, 'Node 3', [0,0,1])");

        // Build the index over all three rows, so the index knows the row the cache does not.
        _database.ExecuteSQL($"CREATE VECTOR INDEX idx_{table}_embedding ON {table}(embedding) USING HNSW");

        float[] query = [0f, 0f, 1f];

        var today = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, table, query, topK: 3);
        var fromIndex = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
            _database, table, query, new GraphRagSqlOptions { UseVectorIndex = true }, topK: 3);

        today.Select(hit => hit.nodeId).Should().Equal(1u, 2u);
        fromIndex.Select(hit => hit.nodeId).Should().Equal(3u, 1u, 2u);
        fromIndex[0].similarityScore.Should().BeApproximately(1.0, 1e-5);
    }

    /// <summary>
    /// T036: the opt-in is not enough on its own — a table that declares no vector index keeps today's cache/scan
    /// answer, comparison by comparison.
    /// </summary>
    [Fact]
    public async Task SemanticSimilaritySearchAsync_WithOptInAndNoDeclaredIndex_KeepsTodaysAnswer()
    {
        const string table = "rag_no_vector_index";
        _database.ExecuteSQL(
            $"CREATE TABLE {table} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(3))");

        await VectorSearchIntegration.InsertEmbeddingsAsync(
            _database,
            table,
            [
                new VectorSearchIntegration.NodeEmbedding(1, [1f, 0f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(2, [0.6f, 0.8f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(3, [0f, 0f, 1f]),
            ]);

        float[] query = [1f, 0f, 0f];

        var today = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, table, query, topK: 3);
        var withOptIn = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
            _database, table, query, new GraphRagSqlOptions { UseVectorIndex = true }, topK: 3);

        withOptIn.Should().Equal(today);
    }

    /// <summary>
    /// T036: with the opt-in unset the answer is the one the cache/scan path produces even when the table does declare
    /// a vector index — no existing ranking moves.
    /// </summary>
    [Fact]
    public async Task SemanticSimilaritySearchAsync_WithOptOut_IgnoresTheDeclaredIndex()
    {
        const string table = "rag_opt_out";
        await VectorSearchIntegration.CreateEmbeddingTableAsync(_database, table, 3, VectorIndexType.Flat);

        await VectorSearchIntegration.InsertEmbeddingsAsync(
            _database,
            table,
            [
                new VectorSearchIntegration.NodeEmbedding(1, [1f, 0f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(2, [0.6f, 0.8f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(3, [0f, 0f, 1f]),
            ]);

        float[] query = [1f, 0f, 0f];

        var today = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, table, query, topK: 3);
        var optedOut = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
            _database, table, query, new GraphRagSqlOptions { UseVectorIndex = false }, topK: 3);

        optedOut.Should().Equal(today);
    }

    /// <summary>
    /// T036 (spec US6 "same top-k on a small corpus"): on a corpus whose index has seen every row, the index leg and
    /// the exact cache leg agree on the top-k — the index is a faster way to the same ranking, not a different one.
    /// </summary>
    [Fact]
    public async Task SemanticSimilaritySearchAsync_WithOptIn_MatchesTheExactTopKOnASmallCorpus()
    {
        const string table = "rag_small_corpus";
        _database.ExecuteSQL(
            $"CREATE TABLE {table} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(3))");

        await VectorSearchIntegration.InsertEmbeddingsAsync(
            _database,
            table,
            [
                new VectorSearchIntegration.NodeEmbedding(1, [1f, 0f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(2, [0.96f, 0.28f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(3, [0.6f, 0.8f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(4, [0f, 0f, 1f]),
            ]);

        // Built after the rows exist: a graph that has seen none of them cannot answer (issue #1056 finding 2).
        _database.ExecuteSQL($"CREATE VECTOR INDEX idx_{table}_embedding ON {table}(embedding) USING DISKANN");

        float[] query = [1f, 0f, 0f];

        var exact = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, table, query, topK: 3);
        var fromIndex = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
            _database, table, query, new GraphRagSqlOptions { UseVectorIndex = true }, topK: 3);

        fromIndex.Select(hit => hit.nodeId).Should().Equal(exact.Select(hit => hit.nodeId));
        for (int i = 0; i < exact.Count; i++)
        {
            // The index reports a hit's distance as a float and the cache path computes the cosine in double, so the
            // same ranking lands within ~1e-7 rather than byte-identical — the ranking is the contract, not the last bit.
            fromIndex[i].similarityScore.Should().BeApproximately(exact[i].similarityScore, 1e-6);
        }
    }

    /// <summary>
    /// T036 (recall gate, not equality — spec 016 notes): on a corpus where the graph answers approximately, the index
    /// leg's top-10 must still recall the exact top-10. Equality is deliberately not asserted: an approximate answer is
    /// allowed to rank a little differently, a wrong one is not.
    /// </summary>
    [Fact]
    public async Task SemanticSimilaritySearchAsync_WithOptIn_HoldsTheRecallGateOnAnApproximateGraph()
    {
        const string table = "rag_recall_embeddings";
        _database.ExecuteSQL(
            $"CREATE TABLE {table} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(8))");

        var embeddings = VectorSearchIntegration.GenerateMockEmbeddings(
            Enumerable.Range(1, 120).Select(index => (ulong)index), dimensions: 8, seed: 7);
        await VectorSearchIntegration.InsertEmbeddingsAsync(_database, table, embeddings);

        _database.ExecuteSQL($"CREATE VECTOR INDEX idx_{table}_embedding ON {table}(embedding) USING DISKANN");

        float[] query = embeddings[42].Embedding;

        var exact = await VectorSearchIntegration.SemanticSimilaritySearchAsync(_database, table, query, topK: 10);
        var fromIndex = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
            _database, table, query, new GraphRagSqlOptions { UseVectorIndex = true }, topK: 10);

        fromIndex.Should().NotBeEmpty();
        double recall = (double)fromIndex.Count(hit => exact.Any(candidate => candidate.nodeId == hit.nodeId))
            / exact.Count;
        recall.Should().BeGreaterThanOrEqualTo(0.9, "the graph may rank differently, but it must find the answer");
    }

    /// <summary>
    /// T035/T036 at the engine level: <see cref="GraphRagEngine"/> carries the options, so a caller that registered
    /// <c>UseVectorIndex</c> gets the index-answered semantic leg out of <c>SearchAsync</c> too — node 3 is in the table
    /// and in the index but not in the process cache, so only the index route can rank it.
    /// </summary>
    [Fact]
    public async Task GraphRagEngine_WithUseVectorIndex_RanksTheNodeTheProcessCacheCannotSee()
    {
        const string graphTable = "rag_index_graph";
        const string embeddingTable = "rag_index_engine_embeddings";

        _database.ExecuteSQL($"CREATE TABLE {graphTable} (source INTEGER, target INTEGER)");
        _database.ExecuteSQL($"INSERT INTO {graphTable} (source, target) VALUES (1, 2)");
        _database.ExecuteSQL($"INSERT INTO {graphTable} (source, target) VALUES (2, 3)");

        _database.ExecuteSQL(
            $"CREATE TABLE {embeddingTable} (node_id INTEGER PRIMARY KEY, content TEXT, embedding VECTOR(3))");
        await VectorSearchIntegration.InsertEmbeddingsAsync(
            _database,
            embeddingTable,
            [
                new VectorSearchIntegration.NodeEmbedding(1, [1f, 0f, 0f]),
                new VectorSearchIntegration.NodeEmbedding(2, [0.6f, 0.8f, 0f]),
            ]);
        _database.ExecuteSQL(
            $"INSERT INTO {embeddingTable} (node_id, content, embedding) VALUES (3, 'Node 3', [0,0,1])");
        _database.ExecuteSQL(
            $"CREATE VECTOR INDEX idx_{embeddingTable}_embedding ON {embeddingTable}(embedding) USING HNSW");

        var engine = new GraphRagEngine(
            _database, graphTable, embeddingTable, 3, new GraphRagSqlOptions { UseVectorIndex = true });

        var ranked = await engine.SearchAsync([0f, 0f, 1f], topK: 3, includeCommunities: false);

        ranked.Should().NotBeEmpty();
        ranked.Should().Contain(result => result.NodeId == 3u);
        ranked[0].NodeId.Should().Be(3u, "the query embedding is node 3's own vector");
    }

    /// <summary>
    /// Reads the declared <c>index_type</c> of one index out of <c>information_schema.indexes</c>.
    /// </summary>
    /// <param name="tableName">The table the index belongs to.</param>
    /// <param name="indexName">The index name.</param>
    /// <returns>The declared index type, upper-cased.</returns>
    private string DeclaredIndexType(string tableName, string indexName)
    {
        var rows = _database.ExecuteQuery(
            "SELECT table_name, index_name, index_type FROM information_schema.indexes", []);
        var match = rows.Single(row =>
            string.Equals(
                Convert.ToString(row["table_name"], CultureInfo.InvariantCulture),
                tableName,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                Convert.ToString(row["index_name"], CultureInfo.InvariantCulture),
                indexName,
                StringComparison.OrdinalIgnoreCase));
        return (Convert.ToString(match["index_type"], CultureInfo.InvariantCulture) ?? string.Empty)
            .Trim()
            .ToUpperInvariant();
    }

    /// <summary>Closes the database and the service provider this class created.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _database.Dispose();
        _provider.Dispose();
        GC.SuppressFinalize(this);
    }
}
