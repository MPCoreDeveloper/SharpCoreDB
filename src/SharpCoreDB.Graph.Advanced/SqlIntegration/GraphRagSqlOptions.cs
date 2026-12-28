#nullable enable

// <copyright file="GraphRagSqlOptions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Graph.Advanced.SqlIntegration;

using System;

/// <summary>
/// Options for GRAPH_RAG SQL provider registration.
/// </summary>
public sealed class GraphRagSqlOptions
{
    /// <summary>
    /// Gets or sets the graph edge table name used by GraphRAG engine.
    /// </summary>
    public string GraphTableName { get; set; } = "graph_edges";

    /// <summary>
    /// Gets or sets the embedding table name used by GraphRAG engine.
    /// </summary>
    public string EmbeddingTableName { get; set; } = "document_embeddings";

    /// <summary>
    /// Gets or sets embedding vector dimensions.
    /// </summary>
    public int EmbeddingDimensions { get; set; } = 16;

    /// <summary>
    /// Gets or sets optional embedding provider delegate.
    /// </summary>
    public Func<string, float[]>? EmbeddingProvider { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether GraphRAG's semantic leg answers from the vector index the embedding
    /// table declares instead of the process-wide embedding cache or a full cosine scan (issue #964, spec 016 G8/US6).
    /// </summary>
    /// <remarks>
    /// Opt-in only and <see langword="false"/> by default: today's cache/scan answers are GraphRAG's documented
    /// behaviour, so no existing ranking moves until a caller asks for the index. With it set, the semantic leg is
    /// answered by <c>ORDER BY vec_distance_cosine(embedding, …) LIMIT k</c>, which the planner resolves against the
    /// live vector index of the table; a table that declares no vector index keeps the cache/scan path unchanged.
    /// </remarks>
    public bool UseVectorIndex { get; set; }
}
