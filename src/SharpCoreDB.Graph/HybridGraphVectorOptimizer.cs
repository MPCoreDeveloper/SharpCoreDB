// <copyright file="HybridGraphVectorOptimizer.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Graph;

using System;
using System.Collections.Generic;

/// <summary>
/// Recommended execution order for hybrid queries.
/// </summary>
public enum ExecutionOrder
{
    /// <summary>No special optimization.</summary>
    Default = 0,

    /// <summary>Execute graph traversal only.</summary>
    GraphOnly = 1,

    /// <summary>Execute vector search only.</summary>
    VectorOnly = 2,

    /// <summary>Execute graph traversal first, then apply vector filtering.</summary>
    GraphThenVector = 3,

    /// <summary>Execute vector search first, then apply graph filtering.</summary>
    VectorThenGraph = 4
}

/// <summary>
/// Hybrid Graph-Vector Query Optimizer.
/// ✅ GraphRAG Phase 3: Combines graph traversal with vector search for RAG pipelines.
/// 
/// Optimizes queries like:
/// SELECT * FROM documents 
/// WHERE doc_id IN (GRAPH_TRAVERSE(knowledge_graph, start, 'references', 3))
/// AND vec_distance_cosine(embedding, query_vec) LESS_THAN 0.2
/// LIMIT 10
/// 
/// Cost-based optimization automatically selects predicate ordering based on:
/// - Estimated graph traversal cardinality (graph fan-out)
/// - Estimated vector search selectivity (similarity threshold)
/// - Index availability
/// </summary>
public sealed class HybridGraphVectorOptimizer
{
    private const double VectorSearchCostPerRow = 0.01; // ~10μs per vector distance calc
    private const double GraphTraversalCostPerRow = 0.001; // ~1μs per ROWREF lookup

    /// <summary>
    /// The cost of fetching one hit's row by key, in milliseconds (~1μs) — the row fetch an index answered top-k adds
    /// on top of the graph walk (issue #964).
    /// </summary>
    private const double IndexRowFetchCostPerRow = 0.001;

    /// <summary>
    /// The search width an index-shaped estimate assumes: the HNSW <c>ef_search</c> / DiskANN <c>L_search</c> default
    /// of <c>VectorSearchOptions</c> (<c>DefaultEfSearch</c> is 50) — the beam one query walks with (issue #964).
    /// </summary>
    private const double IndexSearchListSize = 50;

    /// <summary>
    /// Analyzes a query to detect graph and vector operations.
    /// Provides optimization recommendations based on cardinality estimation.
    /// </summary>
    /// <param name="hasGraphTraversal">Whether the query contains GRAPH_TRAVERSE().</param>
    /// <param name="hasVectorSearch">Whether the query contains vector distance functions.</param>
    /// <param name="graphMaxDepth">Maximum traversal depth for graph operations.</param>
    /// <param name="tableStats">Optional table statistics for cost estimation.</param>
    /// <returns>An optimized execution plan hint with cost breakdown.</returns>
    public QueryOptimizationHint OptimizeHybridQuery(
        bool hasGraphTraversal,
        bool hasVectorSearch,
        int graphMaxDepth = 3,
        TableStatistics? tableStats = null)
    {
        var hint = new QueryOptimizationHint();

        hint.HasGraphTraversal = hasGraphTraversal;
        hint.HasVectorSearch = hasVectorSearch;

        if (!hasGraphTraversal && !hasVectorSearch)
        {
            hint.RecommendedOrder = ExecutionOrder.Default;
            return hint;
        }

        // Cost-based optimization
        if (hasGraphTraversal && hasVectorSearch)
        {
            var graphCost = EstimateGraphTraversalCost(graphMaxDepth, tableStats);
            var vectorCost = EstimateVectorSearchCost(tableStats);

            hint.GraphTraversalCost = graphCost;
            hint.VectorSearchCost = vectorCost;

            // Execute the more selective filter first. With a vector index that rule is no longer the whole story
            // (issue #964): the index-shaped vector cost is log-shaped, so the order is decided by the two estimates.
            // Without an index the comparison is the selectivity one it always was, byte for byte.
            bool graphFirst = tableStats?.HasVectorIndex == true
                ? IsGraphFirstCheaper(graphCost, vectorCost)
                : graphCost.SelectivityRatio < vectorCost.SelectivityRatio;

            if (graphFirst)
            {
                hint.RecommendedOrder = ExecutionOrder.GraphThenVector;
                hint.RecommendedOrder_Reason = $"Graph reduces {graphCost.SelectivityRatio:P1} of rows (cost: {graphCost.EstimatedCostMs:F3}ms); " +
                    $"apply first, then vector filter ({vectorCost.EstimatedCostMs:F3}ms).";
            }
            else
            {
                hint.RecommendedOrder = ExecutionOrder.VectorThenGraph;
                hint.RecommendedOrder_Reason = $"Vector search reduces {vectorCost.SelectivityRatio:P1} of rows (cost: {vectorCost.EstimatedCostMs:F3}ms); " +
                    $"apply first, then graph filter ({graphCost.EstimatedCostMs:F3}ms).";
            }

            hint.TotalEstimatedCostMs = graphCost.EstimatedCostMs + vectorCost.EstimatedCostMs;
        }
        else if (hasGraphTraversal)
        {
            hint.RecommendedOrder = ExecutionOrder.GraphOnly;
            hint.GraphTraversalCost = EstimateGraphTraversalCost(graphMaxDepth, tableStats);
            hint.TotalEstimatedCostMs = hint.GraphTraversalCost.EstimatedCostMs;
        }
        else if (hasVectorSearch)
        {
            hint.RecommendedOrder = ExecutionOrder.VectorOnly;
            hint.VectorSearchCost = EstimateVectorSearchCost(tableStats);
            hint.TotalEstimatedCostMs = hint.VectorSearchCost.EstimatedCostMs;
        }

        return hint;
    }

    /// <summary>
    /// Estimates the cost of executing graph traversal.
    /// </summary>
    private static OperationCost EstimateGraphTraversalCost(
        int maxDepth,
        TableStatistics? tableStats)
    {
        var cost = new OperationCost();

        // Estimate cardinality: assume exponential growth with depth
        var baseDegree = tableStats?.EstimatedAverageDegree ?? 1.5;
        var estimatedNodes = (long)Math.Pow(baseDegree, maxDepth);
        var tableSize = tableStats?.RowCount ?? 10_000;
        var cardinality = Math.Min(estimatedNodes, tableSize);

        cost.EstimatedCardinality = cardinality;
        cost.SelectivityRatio = (double)cardinality / tableSize;
        cost.EstimatedCostMs = cardinality * GraphTraversalCostPerRow;

        return cost;
    }

    /// <summary>
    /// Estimates the cost of executing vector search: log-shaped when the table declares a vector index, one distance
    /// computation per row when it does not (issue #964).
    /// </summary>
    private static OperationCost EstimateVectorSearchCost(TableStatistics? tableStats)
    {
        var cost = new OperationCost();
        var tableSize = tableStats?.RowCount ?? 10_000;

        // Vector search selectivity defaults to 10% (can be refined)
        var selectivity = 0.1;
        var cardinality = (long)(tableSize * selectivity);

        cost.EstimatedCardinality = cardinality;
        cost.SelectivityRatio = selectivity;

        // Issue #964: TableStatistics.HasVectorIndex was ignored here, so a table with an index was costed as a full
        // cosine scan. With an index the leg is a graph walk plus a row fetch per hit; without one the estimate is the
        // scan it always was, byte for byte.
        cost.EstimatedCostMs = tableStats?.HasVectorIndex == true
            ? IndexedVectorSearchCostMs(tableSize, cardinality)
            : tableSize * VectorSearchCostPerRow; // All rows must be scanned

        return cost;
    }

    /// <summary>
    /// The cost of a vector leg a declared index answers (issue #964): a graph walk of <c>log2(rows) × L_search</c>
    /// distance computations, plus one keyed row fetch per returned row — the fetch that turns a hit into a row
    /// without materialising the table (issue #962).
    /// </summary>
    /// <param name="tableSize">The table's row count.</param>
    /// <param name="cardinality">The rows the vector leg is estimated to return.</param>
    /// <returns>The estimated cost in milliseconds.</returns>
    private static double IndexedVectorSearchCostMs(long tableSize, long cardinality)
    {
        var walk = Math.Log2(Math.Max(tableSize, 1)) * IndexSearchListSize;
        return (walk * VectorSearchCostPerRow) + (cardinality * IndexRowFetchCostPerRow);
    }

    /// <summary>
    /// Whether running the graph leg first is the cheaper order when the vector index exists (issue #964): the
    /// graph-then-vector order pays the graph traversal plus a per-row distance computation for every row it kept
    /// (the index cannot serve a top-k narrowed by a traversal), the vector-then-graph order pays the index search plus
    /// one graph lookup per hit.
    /// </summary>
    /// <param name="graphCost">The estimated graph traversal cost.</param>
    /// <param name="vectorCost">The estimated (index-shaped) vector cost.</param>
    /// <returns><see langword="true"/> when the graph leg should run first.</returns>
    private static bool IsGraphFirstCheaper(OperationCost graphCost, OperationCost vectorCost)
    {
        var graphThenVector = graphCost.EstimatedCostMs + (graphCost.EstimatedCardinality * VectorSearchCostPerRow);
        var vectorThenGraph = vectorCost.EstimatedCostMs + (vectorCost.EstimatedCardinality * GraphTraversalCostPerRow);
        return graphThenVector <= vectorThenGraph;
    }
}

/// <summary>
/// Optimization hint for query execution with cost breakdown.
/// </summary>
public class QueryOptimizationHint
{
    /// <summary>
    /// Gets or sets whether the query contains graph traversal.
    /// </summary>
    public bool HasGraphTraversal { get; set; }

    /// <summary>
    /// Gets or sets whether the query contains vector similarity search.
    /// </summary>
    public bool HasVectorSearch { get; set; }

    /// <summary>
    /// Gets or sets the cost of graph traversal execution.
    /// </summary>
    public OperationCost? GraphTraversalCost { get; set; }

    /// <summary>
    /// Gets or sets the cost of vector search execution.
    /// </summary>
    public OperationCost? VectorSearchCost { get; set; }

    /// <summary>
    /// Gets or sets the recommended execution order.
    /// </summary>
    public ExecutionOrder RecommendedOrder { get; set; } = ExecutionOrder.Default;

    /// <summary>
    /// Gets or sets the explanation for the recommended execution order.
    /// </summary>
    public string? RecommendedOrder_Reason { get; set; }

    /// <summary>
    /// Gets or sets the total estimated cost in milliseconds.
    /// </summary>
    public double? TotalEstimatedCostMs { get; set; }
}

/// <summary>
/// Cost estimation for a single operation.
/// </summary>
public class OperationCost
{
    /// <summary>
    /// Gets or sets the estimated number of rows produced.
    /// </summary>
    public long EstimatedCardinality { get; set; }

    /// <summary>
    /// Gets or sets the selectivity ratio (estimated cardinality / total rows).
    /// </summary>
    public double SelectivityRatio { get; set; }

    /// <summary>
    /// Gets or sets the estimated execution cost in milliseconds.
    /// </summary>
    public double EstimatedCostMs { get; set; }
}

/// <summary>
/// Table statistics for cost estimation.
/// </summary>
public class TableStatistics
{
    /// <summary>
    /// Gets or sets the total number of rows in the table.
    /// </summary>
    public long RowCount { get; set; }

    /// <summary>
    /// Gets or sets the estimated average out-degree for graph operations.
    /// </summary>
    public double EstimatedAverageDegree { get; set; } = 1.5;

    /// <summary>
    /// Gets or sets whether a vector index is available.
    /// </summary>
    public bool HasVectorIndex { get; set; }
}
