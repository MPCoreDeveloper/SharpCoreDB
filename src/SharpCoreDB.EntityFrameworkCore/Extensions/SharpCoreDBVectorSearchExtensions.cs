// <copyright file="SharpCoreDBVectorSearchExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using SharpCoreDB.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore.Query;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

/// <summary>
/// Issue #946 (spec 014 FR-3): <c>VectorSearch(d =&gt; d.Embedding, queryVector, k)</c> orders the queryable by the
/// vector distance and keeps the k nearest rows — the engine's <c>ORDER BY vec_distance_*(col, @v) LIMIT k</c>, which
/// its planner answers through a vector index when one exists. Issue #1035: the API is experimental
/// (<c>SCDB9105</c>), the provider's counterpart of EF Core 11's <c>EF9105</c> SQL Server vector API.
/// </summary>
[Experimental(SharpCoreDBDiagnostics.ExperimentalVectorApi)]
public static class SharpCoreDBVectorSearchExtensions
{
    private static readonly MethodInfo VectorDistanceMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.VectorDistance),
            [typeof(DbFunctions), typeof(string), typeof(float[]), typeof(float[])])!;

    private static readonly PropertyInfo FunctionsProperty =
        typeof(EF).GetProperty(nameof(EF.Functions))!;

    /// <summary>Orders <paramref name="source"/> by the distance to <paramref name="queryVector"/> and keeps the k nearest rows.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="source">The query root.</param>
    /// <param name="vectorProperty">The vector property (<c>d =&gt; d.Embedding</c>).</param>
    /// <param name="queryVector">The vector to search with.</param>
    /// <param name="k">How many rows to keep.</param>
    /// <param name="metric">The distance metric: <c>cosine</c> (the default), <c>l2</c> or <c>dot</c>.</param>
    /// <returns>The ordered, limited queryable — compose <c>Where</c>/<c>Select</c> as usual.</returns>
    public static IQueryable<TEntity> VectorSearch<TEntity>(
        this IQueryable<TEntity> source,
        Expression<Func<TEntity, float[]>> vectorProperty,
        float[] queryVector,
        int k,
        string metric = "cosine")
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(vectorProperty);
        ArgumentNullException.ThrowIfNull(queryVector);

        var distanceCall = Expression.Call(
            VectorDistanceMethod,
            Expression.Property(null, FunctionsProperty),
            Expression.Constant(metric),
            vectorProperty.Body,
            Expression.Constant(queryVector));
        var distance = Expression.Lambda<Func<TEntity, double>>(distanceCall, vectorProperty.Parameters[0]);
        return source.OrderBy(distance).Take(k);
    }

    /// <summary>
    /// Marks the search as approximate (EF Core 11's <c>WithApproximate()</c>). The engine's planner already routes
    /// <c>ORDER BY vec_distance_*(col, @v) LIMIT k</c> through a HNSW/DiskANN index when one is declared, so the tagged
    /// query is the same queryable — the call exists so EF 11-shaped code compiles and reads the same way.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="source">The vector search queryable.</param>
    /// <returns>The same queryable.</returns>
    public static IQueryable<TEntity> WithApproximate<TEntity>(this IQueryable<TEntity> source)
        where TEntity : class => source;
}
