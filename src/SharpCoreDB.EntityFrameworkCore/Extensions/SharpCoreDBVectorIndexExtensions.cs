// <copyright file="SharpCoreDBVectorIndexExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Linq.Expressions;

/// <summary>
/// Issue #946 (spec 014 FR-3): <c>HasVectorIndex(d =&gt; d.Embedding, "HNSW")</c> declares a vector index on a
/// <c>float[]</c> property; <c>EnsureCreated</c> emits the engine's
/// <c>CREATE VECTOR INDEX … ON table(column) USING HNSW</c> for it.
/// </summary>
public static class SharpCoreDBVectorIndexExtensions
{
    /// <summary>The annotation that carries the declared vector indexes (`property|algorithm` entries).</summary>
    public const string VectorIndexAnnotation = "SharpCoreDB:VectorIndex";

    /// <summary>Algorithms the engine accepts (spec 016): FLAT, HNSW, DISKANN.</summary>
    private static readonly string[] Algorithms = ["FLAT", "HNSW", "DISKANN"];

    /// <summary>Declares a vector index over a vector property.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="entityTypeBuilder">The entity type builder.</param>
    /// <param name="vectorProperty">The vector property (<c>float[]</c>).</param>
    /// <param name="algorithm">The index algorithm: <c>FLAT</c>, <c>HNSW</c> (the default) or <c>DISKANN</c>.</param>
    /// <returns>The entity type builder, for chaining.</returns>
    public static EntityTypeBuilder<TEntity> HasVectorIndex<TEntity>(
        this EntityTypeBuilder<TEntity> entityTypeBuilder,
        Expression<Func<TEntity, object?>> vectorProperty,
        string algorithm = "HNSW")
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entityTypeBuilder);
        ArgumentNullException.ThrowIfNull(vectorProperty);

        string upperAlgorithm = algorithm.ToUpperInvariant();
        if (Array.IndexOf(Algorithms, upperAlgorithm) < 0)
        {
            throw new ArgumentException(
                $"Unknown vector index algorithm '{algorithm}'. Use FLAT, HNSW or DISKANN.", nameof(algorithm));
        }

        string propertyName = PropertyName(vectorProperty);
        var existing = entityTypeBuilder.Metadata.FindAnnotation(VectorIndexAnnotation)?.Value as string[] ?? [];
        entityTypeBuilder.Metadata.SetAnnotation(
            VectorIndexAnnotation,
            existing.Append($"{propertyName}|{upperAlgorithm}").ToArray());
        return entityTypeBuilder;
    }

    /// <summary>The vector property's name from a lambda (<c>d =&gt; d.Embedding</c>).</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="vectorProperty">The property lambda.</param>
    /// <returns>The property name.</returns>
    private static string PropertyName<TEntity>(Expression<Func<TEntity, object?>> vectorProperty)
    {
        var body = vectorProperty.Body is UnaryExpression { NodeType: ExpressionType.Convert } unary ? unary.Operand : vectorProperty.Body;
        if (body is MemberExpression member)
        {
            return member.Member.Name;
        }

        throw new ArgumentException("HasVectorIndex needs a property reference (d => d.Embedding).", nameof(vectorProperty));
    }
}
