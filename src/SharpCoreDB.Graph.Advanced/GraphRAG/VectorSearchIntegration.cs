#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCoreDB.Graph.Advanced.SqlIntegration;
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
    /// The node key column of the embedding table
    /// (see <see cref="CreateEmbeddingTableAsync(Database, string, int, CancellationToken)"/>).
    /// </summary>
    private const string NodeIdColumn = "node_id";

    /// <summary>The <c>VECTOR</c> column of the embedding table.</summary>
    private const string EmbeddingColumn = "embedding";

    /// <summary>
    /// The <c>index_type</c> values <c>information_schema.indexes</c> reports for a declared vector index (issue #964)
    /// — a plain <c>BTREE</c>/<c>HASH</c> index on the same column cannot answer a similarity query.
    /// </summary>
    private static readonly string[] DeclaredVectorIndexTypes = ["HNSW", "DISKANN", "FLAT"];

    /// <summary>
    /// Represents a node with its embedding vector.
    /// </summary>
    public readonly record struct NodeEmbedding(ulong NodeId, float[] Embedding);

    /// <summary>
    /// Creates a vector-enabled table for storing node embeddings, declaring an HNSW vector index on the embedding
    /// column.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the table to create.</param>
    /// <param name="embeddingDimensions">Dimensions of the embedding vectors.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task CreateEmbeddingTableAsync(
        Database database,
        string tableName,
        int embeddingDimensions,
        CancellationToken cancellationToken = default) =>
        CreateEmbeddingTableAsync(database, tableName, embeddingDimensions, VectorIndexType.Hnsw, cancellationToken);

    /// <summary>
    /// Creates a vector-enabled table for storing node embeddings and declares the vector index its semantic leg may
    /// answer from (issue #964, spec 016 T036): <c>USING HNSW</c> by default, <c>USING DISKANN</c> or <c>USING FLAT</c>
    /// when asked.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the table to create.</param>
    /// <param name="embeddingDimensions">Dimensions of the embedding vectors.</param>
    /// <param name="indexKind">The index kind the statement declares.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="indexKind"/> is not a vector index kind.
    /// </exception>
    public static Task CreateEmbeddingTableAsync(
        Database database,
        string tableName,
        int embeddingDimensions,
        VectorIndexType indexKind,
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

        // Create the vector index for fast similarity search. Issue #984: this used the `CREATE INDEX … WITH
        // (index_type='hnsw', m=16, ef_construction=200)` spelling, which the engine never honoured — the options were
        // dropped in silence and a plain index was declared on the VECTOR column. With the unknown-option refusal of
        // #934 the statement now throws, which turned the Graph.Advanced suite (CI never ran it before) red. The
        // declared vector index is `CREATE VECTOR INDEX … USING HNSW` (docs/Vectors, VectorIndexPersistenceTests); the
        // HNSW defaults are M=16 and ef_construction=200. Issue #964: the kind is the caller's when they name one, so a
        // GraphRAG table can ask for the DISKANN graph (`USING DISKANN`) or the exact FLAT scan (`USING FLAT`).
        var createIndexSql = $@"
            CREATE VECTOR INDEX idx_{tableName}_embedding 
            ON {tableName}(embedding) 
            USING {IndexKeyword(indexKind)}";

        database.ExecuteSQL(createIndexSql);
        EmbeddingCache.TryAdd(tableName, []);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The <c>USING</c> keyword <see cref="VectorIndexType"/> is declared with (issue #964).
    /// </summary>
    /// <param name="indexKind">The index kind.</param>
    /// <returns>The DDL keyword.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="indexKind"/> is not a vector index kind.
    /// </exception>
    private static string IndexKeyword(VectorIndexType indexKind) => indexKind switch
    {
        VectorIndexType.Hnsw => "HNSW",
        VectorIndexType.DiskAnn => "DISKANN",
        VectorIndexType.Flat => "FLAT",
        _ => throw new ArgumentOutOfRangeException(
            nameof(indexKind), indexKind, "Unknown vector index kind for CREATE VECTOR INDEX."),
    };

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
    /// Performs semantic similarity search that answers from the vector index the embedding table declares when
    /// <see cref="GraphRagSqlOptions.UseVectorIndex"/> is set (issue #964, spec 016 T036/US6).
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the embedding table.</param>
    /// <param name="queryEmbedding">Query embedding vector.</param>
    /// <param name="options">The GraphRAG SQL options whose <c>UseVectorIndex</c> switch decides the route.</param>
    /// <param name="topK">Number of top results to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// List of (nodeId, similarityScore) pairs — the same shape the overload without options returns, in the order the
    /// answering leg ranked them.
    /// </returns>
    /// <remarks>
    /// The opt-in is the only thing this overload adds: with <see cref="GraphRagSqlOptions.UseVectorIndex"/> unset the
    /// answer is the one the cache/scan path produces. With it set and a vector index declared on the embedding column,
    /// the leg is answered by the engine's index; see <see cref="TrySemanticSearchFromVectorIndex"/> for what happens
    /// when the index cannot answer.
    /// </remarks>
    public static Task<List<(ulong nodeId, double similarityScore)>> SemanticSimilaritySearchAsync(
        Database database,
        string tableName,
        float[] queryEmbedding,
        GraphRagSqlOptions options,
        int topK = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        ArgumentNullException.ThrowIfNull(options);
        if (topK <= 0) throw new ArgumentOutOfRangeException(nameof(topK));

        if (options.UseVectorIndex
            && TrySemanticSearchFromVectorIndex(
                database, tableName, queryEmbedding, topK, cancellationToken, out var indexedResults))
        {
            return Task.FromResult(indexedResults);
        }

        return SemanticSimilaritySearchAsync(
            database, tableName, queryEmbedding, topK: topK, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Hybrid node retrieval: the semantic leg fused with a lexical leg over each node's content.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">The embedding table (created by <c>CreateEmbeddingTableAsync</c>).</param>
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

    /// <summary>
    /// Answers the semantic leg from the vector index the table declares (issue #964): the declaration is read from
    /// <c>information_schema.indexes</c>, and the top-k comes from <c>ORDER BY vec_distance_cosine(embedding, …) LIMIT
    /// k</c> — the statement the engine's planner resolves against a live <see cref="IVectorIndex"/>.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">Name of the embedding table.</param>
    /// <param name="queryEmbedding">Query embedding vector.</param>
    /// <param name="topK">Number of top results to return.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="results">The index-answered pairs, best first, when this returns <see langword="true"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the index route answered; <see langword="false"/> means "keep today's path".
    /// </returns>
    /// <remarks>
    /// <para>
    /// Why a statement and not a handle on the index: the live graph belongs to the database's own scoped
    /// <c>VectorIndexManager</c>, and the id → row-key map that turns a hit into a row (issue #962) is internal to
    /// <c>SharpCoreDB.VectorSearch</c>. The planner is the engine's supported way to ask an index for a top-k: it
    /// resolves every hit through that map, and it already declines — falling back to a scan — when the graph cannot
    /// answer exactly (a graph that saw none of the rows, issue #1056 finding 2; a hit that no longer resolves, #962).
    /// The answer stays correct in each of those cases; what the opt-in buys is that a scan is no longer the only path.
    /// </para>
    /// <para>
    /// The score is the one this class has always returned: the cosine distance turned into <c>1 - distance</c> and
    /// clamped to [0, 1], so a caller cannot tell an index answer from a scan answer by its shape.
    /// </para>
    /// </remarks>
    private static bool TrySemanticSearchFromVectorIndex(
        Database database,
        string tableName,
        float[] queryEmbedding,
        int topK,
        CancellationToken cancellationToken,
        out List<(ulong nodeId, double similarityScore)> results)
    {
        results = [];

        if (!DeclaresVectorIndex(database, tableName))
        {
            return false;
        }

        List<Dictionary<string, object>> rows;
        try
        {
            rows = database.ExecuteQuery(
                $"SELECT {NodeIdColumn}, vec_distance_cosine({EmbeddingColumn}, @queryVector) AS distance " +
                $"FROM {tableName} ORDER BY distance LIMIT {topK}",
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["queryVector"] = queryEmbedding });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A host that declared the index but never registered the vector SQL functions (AddVectorSupport) has no
            // vec_distance_* to order by, and the engine's own refusals arrive here too. Today's cache/scan path is
            // always available, so an index route that cannot run is a fall-back rather than an error.
            return false;
        }

        var indexed = new List<(ulong nodeId, double similarityScore)>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryReadColumn(row, NodeIdColumn, out var nodeIdValue)
                || !TryReadColumn(row, "distance", out var distanceValue))
            {
                // A row that does not carry what the index route asked for is not an answer — scan instead.
                return false;
            }

            ulong nodeId = Convert.ToUInt64(nodeIdValue, CultureInfo.InvariantCulture);
            double distance = Convert.ToDouble(distanceValue, CultureInfo.InvariantCulture);
            indexed.Add((nodeId, Math.Clamp(1.0 - distance, 0.0, 1.0)));
        }

        if (indexed.Count == 0)
        {
            return false;
        }

        results = indexed;
        return true;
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

    /// <summary>
    /// Whether <paramref name="tableName"/> declares a vector index on its embedding column (issue #964) — what
    /// <c>information_schema.indexes</c> reports with <c>index_type</c> HNSW, DISKANN or FLAT. A plain index on the
    /// same column does not count: it cannot answer a similarity query.
    /// </summary>
    /// <param name="database">The database instance.</param>
    /// <param name="tableName">The table to check.</param>
    /// <returns><see langword="true"/> when the table declares a vector index on the embedding column.</returns>
    private static bool DeclaresVectorIndex(Database database, string tableName)
    {
        List<Dictionary<string, object>> indexes;
        try
        {
            // The whole catalogue rather than a WHERE clause: the view's literal comparison is case-sensitive, and a
            // table declared as `Docs` must not read as "no index". The rows are the in-memory definitions.
            indexes = database.ExecuteQuery(
                "SELECT table_name, column_name, index_type FROM information_schema.indexes", []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        foreach (var row in indexes)
        {
            if (!TryReadColumn(row, "table_name", out var declaredTable)
                || !TryReadColumn(row, "column_name", out var declaredColumn)
                || !TryReadColumn(row, "index_type", out var declaredType))
            {
                continue;
            }

            if (!string.Equals(
                    Convert.ToString(declaredTable, CultureInfo.InvariantCulture),
                    tableName,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    Convert.ToString(declaredColumn, CultureInfo.InvariantCulture),
                    EmbeddingColumn,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string indexType = (Convert.ToString(declaredType, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
            if (DeclaredVectorIndexTypes.Contains(indexType, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads one column out of a result row, matching the name case-insensitively — the planner returns the alias a
    /// statement gave (<c>distance</c>), while a scan returns the table's own spelling (issue #964).
    /// </summary>
    /// <param name="row">The result row.</param>
    /// <param name="name">The column name to look for.</param>
    /// <param name="value">The value found.</param>
    /// <returns><see langword="true"/> when the row carries the column.</returns>
    private static bool TryReadColumn(Dictionary<string, object> row, string name, out object? value)
    {
        foreach (var column in row)
        {
            if (string.Equals(column.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = column.Value;
                return true;
            }
        }

        value = null;
        return false;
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
