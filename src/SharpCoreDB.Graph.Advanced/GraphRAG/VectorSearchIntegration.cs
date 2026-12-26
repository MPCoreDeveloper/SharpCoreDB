#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoreDB.Text;
using SharpCoreDB.VectorSearch;
using SharpCoreDB.VectorSearch.Fusion;

namespace SharpCoreDB.Graph.Advanced.GraphRAG;

/// <summary>
/// Options for the hybrid (lexical + vector) GraphRAG retrieval.
/// </summary>
/// <remarks>
/// The lexical leg is a bounded term-overlap score over each node's <c>content</c> column, not BM25:
/// this package does not reference the lexical index, and pretending otherwise would hide which score
/// actually ranked a node. The two legs are fused by <b>rank</b>, never by raw value.
/// </remarks>
public sealed record GraphRagHybridOptions
{
    /// <summary>Gets the lexical query text (use the vector-only search when there is none).</summary>
    public required string Query { get; init; }

    /// <summary>Gets the fusion balance: 0 = vector-only, 1 = lexical-only, 0.5 = balanced.</summary>
    public double FusionAlpha { get; init; } = 0.5;

    /// <summary>Gets the RRF constant (60 is conventional).</summary>
    public double RrfK { get; init; } = 60.0;
}

/// <summary>
/// Vector search integration for GraphRAG semantic similarity.
/// Provides real semantic search capabilities using SharpCoreDB.VectorSearch.
/// </summary>
public static class VectorSearchIntegration
{
    private static readonly ConcurrentDictionary<string, List<NodeEmbedding>> EmbeddingCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Represents a node with its embedding vector.
    /// </summary>
    public readonly record struct NodeEmbedding(ulong NodeId, float[] Embedding);

    /// <summary>
    /// Creates a vector-enabled table for storing node embeddings.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the table to create.</param>
    /// <param name="embeddingDimensions">Dimensions of the embedding vectors.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task CreateEmbeddingTableAsync(
        Database database,
        string tableName,
        int embeddingDimensions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (embeddingDimensions <= 0) throw new ArgumentOutOfRangeException(nameof(embeddingDimensions));

        // Create table with vector column
        var createTableSql = $@"
            CREATE TABLE {tableName} (
                node_id INTEGER PRIMARY KEY,
                content TEXT,
                embedding VECTOR({embeddingDimensions})
            )";

        database.ExecuteSQL(createTableSql);

        // Create the HNSW vector index for fast similarity search. Issue #984: this used the `CREATE INDEX … WITH
        // (index_type='hnsw', m=16, ef_construction=200)` spelling, which the engine never honoured — the options were
        // dropped in silence and a plain index was declared on the VECTOR column. With the unknown-option refusal of
        // #934 the statement now throws, which turned the Graph.Advanced suite (CI never ran it before) red. The
        // declared vector index is `CREATE VECTOR INDEX … USING HNSW` (docs/Vectors, VectorIndexPersistenceTests); the
        // HNSW defaults are M=16 and ef_construction=200.
        var createIndexSql = $@"
            CREATE VECTOR INDEX idx_{tableName}_embedding 
            ON {tableName}(embedding) 
            USING HNSW";

        database.ExecuteSQL(createIndexSql);
        EmbeddingCache.TryAdd(tableName, []);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Inserts node embeddings into the vector table.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the embedding table.</param>
    /// <param name="embeddings">Node embeddings to insert.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task InsertEmbeddingsAsync(
        Database database,
        string tableName,
        IEnumerable<NodeEmbedding> embeddings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(embeddings);

        var embeddingList = embeddings.ToList();
        List<string> statements = [];
        foreach (var embedding in embeddingList)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var vectorString = $"[{string.Join(",", embedding.Embedding.Select(value => value.ToString(CultureInfo.InvariantCulture)))}]";
            var content = $"Node {embedding.NodeId}";

            statements.Add($"INSERT INTO {tableName} (node_id, content, embedding) VALUES ({embedding.NodeId}, '{content}', {vectorString})");
        }

        database.ExecuteBatchSQL(statements);
        EmbeddingCache[tableName] = embeddingList;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Performs semantic similarity search using vector embeddings.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the embedding table.</param>
    /// <param name="queryEmbedding">Query embedding vector.</param>
    /// <param name="topK">Number of top results to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of (nodeId, similarityScore) pairs.</returns>
    public static Task<List<(ulong nodeId, double similarityScore)>> SemanticSimilaritySearchAsync(
        Database database,
        string tableName,
        float[] queryEmbedding,
        int topK = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (topK <= 0) throw new ArgumentOutOfRangeException(nameof(topK));

        if (EmbeddingCache.TryGetValue(tableName, out var cachedEmbeddings) && cachedEmbeddings.Count > 0)
        {
            var cachedResults = cachedEmbeddings
                .Select(embedding =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var similarityScore = Math.Clamp(1.0 - DistanceMetrics.CosineDistance(embedding.Embedding, queryEmbedding), 0.0, 1.0);
                    return (embedding.NodeId, similarityScore);
                })
                .OrderByDescending(result => result.Item2)
                .Take(topK)
                .Select(result => (nodeId: result.NodeId, similarityScore: result.Item2))
                .ToList();

            return Task.FromResult(cachedResults);
        }

        var rows = database.ExecuteQuery($"SELECT node_id, embedding FROM {tableName}", []);
        var similarityResults = rows
            .Select(row =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var nodeIdKey = row.Keys.FirstOrDefault(key => string.Equals(key, "node_id", StringComparison.OrdinalIgnoreCase))
                    ?? row.Keys.First();
                var embeddingKey = row.Keys.FirstOrDefault(key => string.Equals(key, "embedding", StringComparison.OrdinalIgnoreCase))
                    ?? row.Keys.Last();
                var storedEmbedding = ReadEmbedding(row[embeddingKey]);
                var similarityScore = Math.Clamp(1.0 - DistanceMetrics.CosineDistance(storedEmbedding, queryEmbedding), 0.0, 1.0);

                return (
                    nodeId: Convert.ToUInt64(row[nodeIdKey], CultureInfo.InvariantCulture),
                    similarityScore
                );
            })
            .OrderByDescending(result => result.similarityScore)
            .Take(topK)
            .ToList();

        return Task.FromResult(similarityResults);
    }

    /// <summary>
    /// Hybrid node retrieval: the semantic leg fused with a lexical leg over each node's content.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">The embedding table (created by <see cref="CreateEmbeddingTableAsync"/>).</param>
    /// <param name="queryEmbedding">The query embedding.</param>
    /// <param name="options">The lexical query and the fusion balance.</param>
    /// <param name="topK">Number of results to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The fused (nodeId, score) pairs, best first.</returns>
    public static Task<List<(ulong nodeId, double score)>> HybridSemanticSimilaritySearchAsync(
        Database database,
        string tableName,
        float[] queryEmbedding,
        GraphRagHybridOptions options,
        int topK = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        ArgumentNullException.ThrowIfNull(options);
        if (topK <= 0) throw new ArgumentOutOfRangeException(nameof(topK));
        if (!double.IsFinite(options.FusionAlpha) || options.FusionAlpha < 0.0 || options.FusionAlpha > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.FusionAlpha,
                "fusion alpha must be finite and within [0, 1] (0 = vector-only, 1 = lexical-only)");
        }

        IReadOnlyList<string> queryTerms = ContentTerms(options.Query);

        var vectorLeg = new List<Candidate>();
        var lexicalLeg = new List<Candidate>();

        foreach (var row in database.ExecuteQuery($"SELECT node_id, content, embedding FROM {tableName}", []))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nodeIdKey = row.Keys.FirstOrDefault(key => string.Equals(key, "node_id", StringComparison.OrdinalIgnoreCase))
                ?? row.Keys.First();
            var embeddingKey = row.Keys.FirstOrDefault(key => string.Equals(key, "embedding", StringComparison.OrdinalIgnoreCase))
                ?? row.Keys.Last();

            ulong nodeId = Convert.ToUInt64(row[nodeIdKey], CultureInfo.InvariantCulture);
            string key = nodeId.ToString(CultureInfo.InvariantCulture);

            float distance = DistanceMetrics.CosineDistance(ReadEmbedding(row[embeddingKey]), queryEmbedding);
            vectorLeg.Add(new Candidate(key, distance));

            if (queryTerms.Count > 0)
            {
                var contentKey = row.Keys.FirstOrDefault(k => string.Equals(k, "content", StringComparison.OrdinalIgnoreCase));
                string content = contentKey is null
                    ? string.Empty
                    : Convert.ToString(row[contentKey], CultureInfo.InvariantCulture) ?? string.Empty;

                double overlap = TermOverlap(queryTerms, content);
                if (overlap > 0.0)
                {
                    // Fusion consumes ranks, so the lexical "score" only has to order its leg; a smaller
                    // number means a better match, matching the vector leg's convention.
                    lexicalLeg.Add(new Candidate(key, (float)(1.0 - overlap)));
                }
            }
        }

        if (vectorLeg.Count == 0)
        {
            return Task.FromResult(new List<(ulong nodeId, double score)>());
        }

        // Fusion assigns ranks from position, so each leg is handed over best-first.
        vectorLeg.Sort(static (a, b) => a.Score.CompareTo(b.Score));
        lexicalLeg.Sort(static (a, b) => a.Score.CompareTo(b.Score));

        var weights = new FusionWeights(options.FusionAlpha, 1.0 - options.FusionAlpha, options.RrfK);
        IReadOnlyList<FusedHit> fused = ReciprocalRankFusion.Fuse(lexicalLeg, vectorLeg, weights);

        var results = fused.Take(topK)
            .Select(hit => (ulong.Parse(hit.ChunkId, CultureInfo.InvariantCulture), hit.Score))
            .ToList();

        return Task.FromResult(results);
    }

    /// <summary>Generates mock embeddings for testing (in production, use real embedding models).</summary>
    /// <param name="nodeIds">Node IDs to generate embeddings for.</param>
    /// <param name="dimensions">Embedding dimensions.</param>
    /// <param name="seed">Random seed for reproducible results.</param>
    /// <returns>List of node embeddings.</returns>
    public static List<NodeEmbedding> GenerateMockEmbeddings(
        IEnumerable<ulong> nodeIds,
        int dimensions,
        int seed = 42)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (dimensions <= 0) throw new ArgumentOutOfRangeException(nameof(dimensions));

        // Random is used to generate deterministic mock/test data, not secrets.
        var random = new Random(seed); // NOSONAR:S2245
        var embeddings = new List<NodeEmbedding>();

        foreach (var nodeId in nodeIds)
        {
            var embedding = new float[dimensions];
            for (int i = 0; i < dimensions; i++)
            {
                // Generate normalized random vectors
                embedding[i] = (float)(random.NextDouble() * 2 - 1);
            }

            // Normalize the vector
            var magnitude = Math.Sqrt(embedding.Sum(x => x * x));
            for (int i = 0; i < dimensions; i++)
            {
                embedding[i] /= (float)magnitude;
            }

            embeddings.Add(new NodeEmbedding(nodeId, embedding));
        }

        return embeddings;
    }

    /// <summary>The query's distinct content (non-stop) terms, lower-cased.</summary>
    private static IReadOnlyList<string> ContentTerms(string query)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        terms.AddRange(Tokenize(query).Where(token => seen.Add(token) && !EnglishStopWords.IsStopTerm(token)));
        return terms;
    }

    /// <summary>How much of the query's vocabulary a node's content holds, in [0, 1].</summary>
    private static double TermOverlap(IReadOnlyList<string> queryTerms, string content)
    {
        if (queryTerms.Count == 0 || string.IsNullOrWhiteSpace(content))
        {
            return 0.0;
        }

        var contentTerms = new HashSet<string>(Tokenize(content), StringComparer.Ordinal);
        int present = queryTerms.Count(term => contentTerms.Contains(term));
        return (double)present / queryTerms.Count;
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        var current = new System.Text.StringBuilder(16);
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
                continue;
            }

            if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    /// <summary>
    /// Reads a stored vector whatever shape the engine returned it in: SharpCoreDB hands a
    /// <c>VECTOR</c> column back as <c>float[]</c>, while older rows and other providers carry the
    /// textual form. Reading every value with <c>Convert.ToString</c> produced
    /// <c>"System.Single[]"</c> and a <see cref="FormatException"/> — which is what this fixes.
    /// </summary>
    private static float[] ReadEmbedding(object? value) => value switch
    {
        null => throw new InvalidOperationException("Embedding value was null."),
        float[] typed => typed,
        ReadOnlyMemory<float> memory => memory.ToArray(),
        IEnumerable<float> sequence => sequence.ToArray(),
        _ => ParseEmbeddingText(Convert.ToString(value, CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException("Embedding value was null.")),
    };

    /// <summary>
    /// Parses vector text returned by SharpCoreDB into a float array.
    /// </summary>
    private static float[] ParseEmbeddingText(string embeddingText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(embeddingText);

        var trimmed = embeddingText.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return [];
        }

        return trimmed
            .Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => float.Parse(value.Trim('[', ']'), CultureInfo.InvariantCulture))
            .ToArray();
    }

    /// <summary>
    /// Computes semantic distance between two embeddings.
    /// </summary>
    /// <param name="embedding1">First embedding.</param>
    /// <param name="embedding2">Second embedding.</param>
    /// <returns>Cosine similarity (1.0 = identical, 0.0 = orthogonal, -1.0 = opposite).</returns>
    /// <summary>
    /// Munarium-inspired semantic similarity hook. The current implementation is pure vector cosine;
    /// hybrid fusion lives in <c>SharpCoreDB.HybridSearch.HybridSearchEngine</c>, which reads
    /// <see cref="VectorSearchOptions.HybridFusionAlpha"/> when it is constructed with those options.
    /// </summary>
    public static double ComputeSemanticSimilarity(float[] embedding1, float[] embedding2)
    {
        // Pure vector for now; hybrid fusion can be wired via VectorSearchOptions in future extension
        return ComputePureVectorSimilarity(embedding1, embedding2);
    }

    private static double ComputePureVectorSimilarity(float[] embedding1, float[] embedding2)
    {
        ArgumentNullException.ThrowIfNull(embedding1);
        ArgumentNullException.ThrowIfNull(embedding2);

        if (embedding1.Length != embedding2.Length)
        {
            throw new ArgumentException("Embeddings must have the same dimensions");
        }

        // Cosine similarity: dot product / (magnitude1 * magnitude2)
        var dotProduct = embedding1.Zip(embedding2, (a, b) => a * b).Sum();
        var magnitude1 = Math.Sqrt(embedding1.Sum(x => x * x));
        var magnitude2 = Math.Sqrt(embedding2.Sum(x => x * x));

        if (magnitude1 == 0 || magnitude2 == 0)
        {
            return 0.0; // Handle zero vectors
        }

        return dotProduct / (magnitude1 * magnitude2);
    }

    /// <summary>
    /// Validates that a table has the required vector columns.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the table to validate.</param>
    /// <returns>True if table is properly configured for vector search.</returns>
    public static bool ValidateVectorTable(Database database, string tableName)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        try
        {
            // Check if table exists and has embedding column
            var testQuery = $"SELECT node_id, embedding FROM {tableName} LIMIT 1";
            database.ExecuteQuery(testQuery, []);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
