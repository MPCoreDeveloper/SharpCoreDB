# Example GraphRAG workflow with DISKANN

**A `DISKANN` vector index behind GraphRAG's semantic leg — opt-in, and off by default**

This page is the workflow the code supports today (issue #964, epic DiskANN E6, spec 016 G8/US6). It combines:
- `DiskAnnIndex` — the RAM-resident Vamana graph (`CREATE VECTOR INDEX … USING DISKANN`).
- GraphRAG's semantic leg answered by that index (`GraphRagSqlOptions.UseVectorIndex`).
- Content-verified artifacts (`VectorSearchOptions.UseContentVerifiedArtifacts` + `VectorIndexManager`).
- Rank fusion with a lexical leg (`GraphRagHybridOptions`).

> **What this page used to claim.** The earlier version of this example showed `db.AddVectorSupport(…)`,
> `db.GetVectorIndex(…)`, `index.Manifest`, `GraphRagProjection`, `PerformGraphRagSearchAsync` and a
> `result.Manifest` on a ranked result. None of those exist. Registration is `IServiceCollection.AddVectorSupport()`
> (a service-collection extension, not a database method); the live index is owned by the database's own scoped
> `VectorIndexManager` and is reached through SQL — or through a `VectorIndexManager` the host itself created; a
> manifest is a `VectorIndexManager` surface (`GetManifest` / `VerifyIndex`), not a result field. This page now says
> what runs.

## 1. Setup (C# — .NET 11)

```csharp
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Graph.Advanced.GraphRAG;
using SharpCoreDB.Graph.Advanced.SqlIntegration;
using SharpCoreDB.VectorSearch;

var services = new ServiceCollection();
services.AddSharpCoreDB();                                   // the engine
services.AddVectorSupport(options =>
{
    options.UseContentVerifiedArtifacts = true;              // build + self-verify a v2 manifest per index
    options.DefaultDiskAnnMaxNeighbors = 64;                 // USING DISKANN defaults, overridable per statement
    options.MaxMemoryMB = 1024;
});

// Optional: the GRAPH_RAG SQL clause (SELECT … GRAPH_RAG 'question' TOP_K 5 …) and its options.
services.AddSharpCoreDBGraphRagSql(options =>
{
    options.GraphTableName = "knowledge_graph";
    options.EmbeddingTableName = "node_embeddings";
    options.EmbeddingDimensions = 1536;
    options.UseVectorIndex = true;                           // issue #964 opt-in (default false)
});

var provider = services.BuildServiceProvider();
var db = new Database(provider, "graphrag_with_diskann", "master_password", isReadOnly: false);
```

`VectorSearchOptions.HybridFusionAlpha` is read by `HybridSearchEngine`, **not** by GraphRAG — GraphRAG's own
balance is `GraphRagHybridOptions.FusionAlpha` (see §5).

## 2. Create the tables and the DISKANN index

```csharp
// The graph edge table GraphLoader reads.
db.ExecuteSQL("""
    CREATE TABLE knowledge_graph (
        source_id INTEGER,
        target_id INTEGER,
        relationship TEXT
    )
    """);

// The embedding table + its declared vector index, in one call.
// VectorIndexType.DiskAnn declares `CREATE VECTOR INDEX … USING DISKANN`; Hnsw (the default) and Flat work too.
await VectorSearchIntegration.CreateEmbeddingTableAsync(
    db, "node_embeddings", 1536, VectorIndexType.DiskAnn);

// Or declare/rebuild the index yourself, with the DISKANN graph knobs (issue #960):
db.ExecuteSQL("""
    CREATE VECTOR INDEX idx_node_embeddings
    ON node_embeddings(embedding)
    USING DISKANN (max_neighbors = 64, construction_list_size = 300, query_list_size = 150)
    """);
```

`CREATE VECTOR INDEX` registers the definition and builds the live graph **from the rows that exist at that
moment**. A graph that has seen none of the rows answers with nothing, and the engine then scans instead
(issue #1056 finding 2) — so build the index after the embeddings are in. `information_schema.indexes` reports the
declaration (`index_name`, `column_name`, `index_type` = `HNSW` / `DISKANN` / `FLAT`).

## 3. Ingest embeddings

```csharp
// Any embedding source: your LLM call, a projection, an event-sourced replay. Vectors must match the column's
// declared dimensions.
var embeddings = new List<VectorSearchIntegration.NodeEmbedding>
{
    new(42, EmbeddingOf("xAI Grok is helpful")),
    new(43, EmbeddingOf("the harbour at dawn")),
};

await VectorSearchIntegration.InsertEmbeddingsAsync(db, "node_embeddings", embeddings);
db.ExecuteSQL("INSERT INTO knowledge_graph VALUES (42, 43, 'references')");
```

`InsertEmbeddingsAsync` writes the rows **and** fills the process-wide embedding cache GraphRAG's default leg reads.
That cache is the reason the index leg is opt-in: the cache is only as fresh as the last `InsertEmbeddingsAsync`,
while the index is only as fresh as its last build.

## 4. Query: the semantic leg answered by the index

```csharp
var options = new GraphRagSqlOptions { UseVectorIndex = true };
float[] queryEmbedding = EmbeddingOf("What is the latest on xAI Grok?");

// Just the semantic leg, top-k (the same shape as the cache/scan overload):
var hits = await VectorSearchIntegration.SemanticSimilaritySearchAsync(
    db, "node_embeddings", queryEmbedding, options, topK: 10);
foreach (var (nodeId, similarityScore) in hits)
{
    Console.WriteLine($"Node {nodeId}: {similarityScore:P2}");
}

// Or the full GraphRAG search (semantic leg + graph context + community ranking), with the same opt-in:
var engine = new GraphRagEngine(
    db, "knowledge_graph", "node_embeddings", 1536, options);

var ranked = await engine.SearchAsync(queryEmbedding, topK: 5, maxHops: 2);
foreach (var result in ranked)
{
    Console.WriteLine(
        $"Node {result.NodeId}: combined {result.CombinedScore:P2} " +
        $"(semantic {result.SemanticScore:P2}, topological {result.TopologicalScore:P2}, " +
        $"community {result.CommunityScore:P2})");
}
```

What the opt-in does (`VectorSearchIntegration.SemanticSimilaritySearchAsync`): with `UseVectorIndex` set and a
vector index declared on the embedding column, the leg is answered by
`SELECT node_id, vec_distance_cosine(embedding, @q) AS distance … ORDER BY distance LIMIT k` — the statement the
planner resolves against the live `IVectorIndex`, resolving each hit through its row key (issue #962). When the
engine declines the index (a graph that saw none of the rows, a hit that no longer resolves, a host that never
registered `AddVectorSupport`) the same statement scans and the answer stays correct. With `UseVectorIndex` unset —
the default — the cache/scan path answers exactly as it did before #964, so no existing ranking moves.

## 5. Hybrid ranking (semantic + lexical, by rank)

```csharp
var fused = await VectorSearchIntegration.HybridSemanticSimilaritySearchAsync(
    db,
    "node_embeddings",
    queryEmbedding,
    new GraphRagHybridOptions { Query = "latest xAI Grok news", FusionAlpha = 0.5 },
    topK: 10);
```

The lexical leg is a bounded term-overlap score over each node's `content` column — not BM25: this package does
not reference the lexical index, and pretending otherwise would hide which score ranked a node. The two legs are
fused by **rank** (reciprocal rank fusion), never by raw value. `FusionAlpha` 0 = vector-only, 1 = lexical-only.

## 6. Content-verified artifacts (what actually exists)

`VectorSearchOptions.UseContentVerifiedArtifacts = true` makes `VectorIndexManager` compute and self-verify a v2
manifest for every index it builds and retain it. A host that wants to inspect it owns the manager the database
writes into:

```csharp
var manager = provider.GetRequiredService<VectorIndexManager>().CreateScoped("graphrag_with_diskann");
db.SetVectorQueryOptimizer(new VectorQueryOptimizer(manager));   // the database builds its indexes here

// … create the table, insert embeddings, CREATE VECTOR INDEX …

var manifest = manager.GetManifest("node_embeddings", "embedding");   // null unless the option is on
if (manifest is not null)
{
    var verification = manager.VerifyIndex("node_embeddings", "embedding");  // BuildResult: success or a refusal
    Console.WriteLine($"{manifest.ArtifactId}: {verification}");
}
```

Beside a directory database the engine also persists each built index as a fingerprinted artifact and restores it
on the next open only when the vector column still matches; a graph that has fallen behind is discarded and the
query scans.

## Why this workflow

- **The index is used, not bypassed**: the semantic leg is a graph walk plus a row fetch per hit instead of a
  cosine distance computation for every row.
- **Opt-in**: `UseVectorIndex` defaults to `false`, so no existing GraphRAG answer moves.
- **Hybrid fusion** by rank through `GraphRagHybridOptions`.
- **Verifiable artifacts** (canonical SHA-256 manifest + `BuildResult`) when `UseContentVerifiedArtifacts` is on.
- Fully native C# 15 / .NET 11, no Rust.

See also:
- `docs/Vectors/DISKANN_SQL_DDL.md` — the `CREATE VECTOR INDEX … USING DISKANN (…)` grammar.
- `src/SharpCoreDB.VectorSearch/Index/DiskAnnIndex.cs`
- `src/SharpCoreDB.Graph.Advanced/GraphRAG/VectorSearchIntegration.cs`
- `tests/SharpCoreDB.Graph.Advanced.Tests/GraphRagVectorIndexTests.cs` (issue #964)

