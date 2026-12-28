// <copyright file="SharpCoreDBVectorIndexExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpCoreDB.EntityFrameworkCore.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

/// <summary>
/// Issue #946 (spec 014 FR-3): <c>HasVectorIndex(d =&gt; d.Embedding, "HNSW")</c> declares a vector index on a
/// <c>float[]</c> property; <c>EnsureCreated</c> emits the engine's
/// <c>CREATE VECTOR INDEX … ON table(column) USING HNSW</c> for it, and a migration does the same from the
/// <c>CreateIndexOperation</c> the model differ derives (issue #1035).
/// </summary>
public static class SharpCoreDBVectorIndexExtensions
{
    /// <summary>
    /// The entity-type annotation that carries the declared vector indexes (`property|algorithm` entries); the
    /// <c>EnsureCreated</c> path reads it.
    /// </summary>
    public const string VectorIndexAnnotation = "SharpCoreDB:VectorIndex";

    /// <summary>
    /// Issue #1035: the annotation that carries a vector index's algorithm (<c>FLAT</c>, <c>HNSW</c> or
    /// <c>DISKANN</c>) on the <c>IIndex</c> the declaration also creates. The migrations model differ turns that index
    /// into a <c>CreateIndexOperation</c> (an index annotation does not travel into the relational model, so the
    /// operation itself carries none) and <c>SharpCoreDBMigrationsSqlGenerator</c> reads the algorithm from the
    /// operation or the target model's index and emits the engine's
    /// <c>CREATE VECTOR INDEX … USING &lt;algorithm&gt;</c> instead of a plain <c>CREATE INDEX</c>.
    /// </summary>
    public const string VectorIndexAlgorithmAnnotation = "SharpCoreDB:VectorIndexAlgorithm";

    /// <summary>Algorithms the engine accepts (spec 016): FLAT, HNSW, DISKANN.</summary>
    private static readonly string[] Algorithms = ["FLAT", "HNSW", "DISKANN"];

    /// <summary>Declares a vector index over a vector property.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="entityTypeBuilder">The entity type builder.</param>
    /// <param name="vectorProperty">The vector property (<c>float[]</c>).</param>
    /// <param name="algorithm">The index algorithm: <c>FLAT</c>, <c>HNSW</c> (the default) or <c>DISKANN</c>.</param>
    /// <returns>The entity type builder, for chaining.</returns>
    [Experimental(SharpCoreDBDiagnostics.ExperimentalVectorApi)]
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

        // Issue #1035: the declaration is also a real EF index, so a migration scaffolded from the model sees it; the
        // algorithm rides on the index's own annotation and the migrations SQL generator emits CREATE VECTOR INDEX for
        // it. EF's single-property index naming (IX_<table>_<column>) is the name EnsureCreated gives it, so both DDL
        // paths declare the same index.
        entityTypeBuilder
            .HasIndex(vectorProperty)
            .HasAnnotation(VectorIndexAlgorithmAnnotation, upperAlgorithm);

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
