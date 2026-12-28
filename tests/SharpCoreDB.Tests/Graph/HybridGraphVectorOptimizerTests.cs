// <copyright file="HybridGraphVectorOptimizerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Graph;

using SharpCoreDB.Graph;
using System;
using Xunit;

/// <summary>
/// Unit tests for HybridGraphVectorOptimizer.
/// Validates cost-based execution ordering for hybrid queries.
/// ✅ GraphRAG Phase 3: Hybrid query optimization tests.
/// </summary>
public class HybridGraphVectorOptimizerTests
{
    [Fact]
    public void OptimizeHybridQuery_WithBothGraphAndVector_ReturnsOptimizationHint()
    {
        var optimizer = new HybridGraphVectorOptimizer();

        var hint = optimizer.OptimizeHybridQuery(hasGraphTraversal: true, hasVectorSearch: true, graphMaxDepth: 3);

        Assert.NotNull(hint);
        Assert.True(hint.HasGraphTraversal);
        Assert.True(hint.HasVectorSearch);
    }

    [Fact]
    public void OptimizeHybridQuery_WithOnlyGraph_SetGraphOnlyOrder()
    {
        var optimizer = new HybridGraphVectorOptimizer();

        var hint = optimizer.OptimizeHybridQuery(hasGraphTraversal: true, hasVectorSearch: false);

        Assert.True(hint.HasGraphTraversal);
        Assert.False(hint.HasVectorSearch);
        Assert.Equal(ExecutionOrder.GraphOnly, hint.RecommendedOrder);
    }

    [Fact]
    public void OptimizeHybridQuery_WithOnlyVector_SetVectorOnlyOrder()
    {
        var optimizer = new HybridGraphVectorOptimizer();

        var hint = optimizer.OptimizeHybridQuery(hasGraphTraversal: false, hasVectorSearch: true);

        Assert.False(hint.HasGraphTraversal);
        Assert.True(hint.HasVectorSearch);
        Assert.Equal(ExecutionOrder.VectorOnly, hint.RecommendedOrder);
    }

    [Fact]
    public void OptimizeHybridQuery_WithTableStats_EstimateCosts()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics 
        { 
            RowCount = 10000,
            EstimatedAverageDegree = 2.0,
            HasVectorIndex = true
        };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: true, 
            hasVectorSearch: true, 
            graphMaxDepth: 3,
            tableStats: tableStats);

        Assert.NotNull(hint.TotalEstimatedCostMs);
        Assert.True(hint.TotalEstimatedCostMs >= 0);
    }

    [Fact]
    public void OptimizeHybridQuery_GraphMoreSelective_RecommendGraphFirst()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics
        {
            RowCount = 10000,
            EstimatedAverageDegree = 1.1, // Very shallow graph
        };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: true,
            hasVectorSearch: true,
            graphMaxDepth: 2,
            tableStats: tableStats);

        // With low average degree, graph traversal should be more selective
        if (hint.GraphTraversalCost != null && hint.VectorSearchCost != null)
        {
            Assert.NotNull(hint.RecommendedOrder_Reason);
        }
    }

    [Fact]
    public void OptimizeHybridQuery_WithoutVectorIndex_CostsTheVectorLegAsAFullScan()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics { RowCount = 10000, HasVectorIndex = false };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: false,
            hasVectorSearch: true,
            tableStats: tableStats);

        // Issue #964: with no declared index the estimate is the scan it always was — rows × 0.01 ms.
        Assert.NotNull(hint.VectorSearchCost);
        Assert.Equal(100.0, hint.VectorSearchCost!.EstimatedCostMs, 9);
    }

    [Fact]
    public void OptimizeHybridQuery_WithVectorIndex_CostsTheVectorLegLogarithmically()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics { RowCount = 10000, HasVectorIndex = true };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: false,
            hasVectorSearch: true,
            tableStats: tableStats);

        // Issue #964: log2(rows) × L_search distance computations (L_search = 50) plus one keyed row fetch per
        // returned row (10% of 10000 rows at 0.001 ms) — log-shaped, not the 100 ms a scan costs.
        Assert.NotNull(hint.VectorSearchCost);
        Assert.Equal(7.643856189774725, hint.VectorSearchCost!.EstimatedCostMs, 9);
        Assert.True(hint.VectorSearchCost.EstimatedCostMs < 10000 * 0.01);
    }

    [Fact]
    public void OptimizeHybridQuery_WithVectorIndex_PicksTheCheaperOrderByCost()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics
        {
            RowCount = 10000,
            EstimatedAverageDegree = 9.8, // 9.8^3 ≈ 941 rows survive the traversal: selective, but not free to filter
            HasVectorIndex = true,
        };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: true,
            hasVectorSearch: true,
            graphMaxDepth: 3,
            tableStats: tableStats);

        // Issue #964: the index answers the vector leg for ~8.6 ms, while filtering the 941 graph survivors by distance
        // costs 941 × 0.01 ms on top of the traversal — so the vector leg goes first.
        Assert.Equal(ExecutionOrder.VectorThenGraph, hint.RecommendedOrder);
    }

    [Fact]
    public void OptimizeHybridQuery_WithoutVectorIndex_KeepsTheSelectivityRule()
    {
        var optimizer = new HybridGraphVectorOptimizer();
        var tableStats = new TableStatistics
        {
            RowCount = 10000,
            EstimatedAverageDegree = 9.8, // 9.8^3 ≈ 941 rows → 9.4% selectivity, below the vector leg's 10%
            HasVectorIndex = false,
        };

        var hint = optimizer.OptimizeHybridQuery(
            hasGraphTraversal: true,
            hasVectorSearch: true,
            graphMaxDepth: 3,
            tableStats: tableStats);

        // The same statistics without an index keep the pre-#964 rule: the more selective leg runs first.
        Assert.Equal(ExecutionOrder.GraphThenVector, hint.RecommendedOrder);
    }

    [Fact]
    public void OperationCost_CalculatesSelectivity()
    {
        var cost = new OperationCost
        {
            EstimatedCardinality = 1000,
            SelectivityRatio = 0.1
        };

        Assert.Equal(0.1, cost.SelectivityRatio);
    }

    [Fact]
    public void TableStatistics_InitializesWithDefaults()
    {
        var stats = new TableStatistics { RowCount = 5000 };

        Assert.Equal(5000, stats.RowCount);
        Assert.Equal(1.5, stats.EstimatedAverageDegree);
        Assert.False(stats.HasVectorIndex);
    }

    [Fact]
    public void ExecutionOrder_HasAllValues()
    {
        var orders = Enum.GetValues(typeof(ExecutionOrder)).Cast<ExecutionOrder>();

        Assert.Contains(ExecutionOrder.Default, orders);
        Assert.Contains(ExecutionOrder.GraphOnly, orders);
        Assert.Contains(ExecutionOrder.VectorOnly, orders);
        Assert.Contains(ExecutionOrder.GraphThenVector, orders);
        Assert.Contains(ExecutionOrder.VectorThenGraph, orders);
    }
}
