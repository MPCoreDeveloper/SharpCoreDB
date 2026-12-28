// <copyright file="SharpCoreDBJsonIndexExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Linq.Expressions;
using System.Text;

/// <summary>
/// Issue #1078: <c>HasJsonIndex(d =&gt; d.Doc, "$.Address.City")</c> declares the engine's SQL/JSON path index (issue
/// #957) over a JSON document column — <c>EnsureCreated</c> emits
/// <c>CREATE JSON INDEX … ON table(column) FOR ('$.path')</c> for it, and a migration does the same from the
/// <c>CreateIndexOperation</c> the model differ derives, exactly as <c>HasVectorIndex</c> does for a vector index
/// (issues #946/#1035).
/// </summary>
public static class SharpCoreDBJsonIndexExtensions
{
    /// <summary>
    /// The entity-type annotation that carries the declared JSON path indexes (<c>property|path</c> entries); the
    /// <c>EnsureCreated</c> path reads it, the way it reads
    /// <see cref="SharpCoreDBVectorIndexExtensions.VectorIndexAnnotation"/>.
    /// </summary>
    public const string JsonIndexAnnotation = "SharpCoreDB:JsonIndex";

    /// <summary>
    /// The annotation that carries a JSON path index's path (<c>$.Address.City</c>) on the <c>IIndex</c> the
    /// declaration also creates. An index annotation does not travel into the relational model, so
    /// <c>SharpCoreDBMigrationsSqlGenerator</c> reads the path from the operation when a hand-written migration puts it
    /// there and otherwise from the target model's index of the same table and name — the way the vector index's
    /// algorithm is read (issue #1035).
    /// </summary>
    public const string JsonIndexPathAnnotation = "SharpCoreDB:JsonIndexPath";

    /// <summary>Declares a JSON path index over a JSON document column.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="entityTypeBuilder">The entity type builder.</param>
    /// <param name="jsonProperty">The JSON document property (a <c>TEXT</c> column holding JSON).</param>
    /// <param name="path">
    /// The JSON path the index covers (<c>$.Address.City</c>), one per index: the engine's path index selects at most
    /// one element.
    /// </param>
    /// <returns>The entity type builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The path is not a JSON path, or the lambda names no property.</exception>
    /// <example>
    /// <code>
    /// modelBuilder.Entity&lt;Contact&gt;(b =&gt; b.HasJsonIndex(c =&gt; c.Doc, "$.Address.City"));
    /// // EnsureCreated / a migration:
    /// // CREATE JSON INDEX IX_Contacts_Doc_Address_City ON Contacts(Doc) FOR ('$.Address.City')
    /// </code>
    /// </example>
    public static EntityTypeBuilder<TEntity> HasJsonIndex<TEntity>(
        this EntityTypeBuilder<TEntity> entityTypeBuilder,
        Expression<Func<TEntity, object?>> jsonProperty,
        string path)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entityTypeBuilder);
        ArgumentNullException.ThrowIfNull(jsonProperty);
        ArgumentNullException.ThrowIfNull(path);

        string declaredPath = path.Trim();
        if (declaredPath.Length < 2 || declaredPath[0] != '$')
        {
            throw new ArgumentException(
                $"HasJsonIndex needs a JSON path that starts with the root '$' ('$.Address.City'); '{path}' is not one.",
                nameof(path));
        }

        string propertyName = PropertyName(jsonProperty);
        var existing = entityTypeBuilder.Metadata.FindAnnotation(JsonIndexAnnotation)?.Value as string[] ?? [];
        entityTypeBuilder.Metadata.SetAnnotation(
            JsonIndexAnnotation,
            existing.Append($"{propertyName}|{declaredPath}").ToArray());

        // The declaration is also a real EF index, so a migration scaffolded from the model sees it and the differ
        // produces a CreateIndexOperation for it. The name carries the path — several JSON indexes may sit on one
        // document column — and is the one EnsureCreated gives the index too, so both DDL paths declare the same index.
        var tableName = entityTypeBuilder.Metadata.GetTableName() ?? entityTypeBuilder.Metadata.ClrType.Name;
        var columnName = entityTypeBuilder.Metadata.FindProperty(propertyName)?.GetColumnName() ?? propertyName;
        entityTypeBuilder
            .HasIndex(jsonProperty, IndexName(tableName, columnName, declaredPath))
            .HasAnnotation(JsonIndexPathAnnotation, declaredPath);

        return entityTypeBuilder;
    }

    /// <summary>
    /// The name both DDL paths give a JSON path index: <c>IX_&lt;table&gt;_&lt;column&gt;_&lt;path token&gt;</c>, where
    /// the path token is the path without its leading <c>$</c> and with every character that is not a letter or digit
    /// folded to <c>_</c> and the folded characters at either end dropped (<c>$.Address.City</c> becomes
    /// <c>Address_City</c>, <c>$.a</c> becomes <c>a</c>). Several JSON indexes over one column are told apart by their
    /// path, which is what makes more than one of them possible.
    /// </summary>
    /// <param name="table">The table the index is on.</param>
    /// <param name="column">The JSON document column.</param>
    /// <param name="path">The JSON path.</param>
    /// <returns>The index name.</returns>
    internal static string IndexName(string table, string column, string path)
    {
        var token = new StringBuilder(path.Length);
        foreach (var character in path.Trim())
        {
            token.Append(char.IsLetterOrDigit(character) ? character : '_');
        }

        var trimmed = token.ToString().Trim('_');
        return trimmed.Length == 0
            ? $"IX_{table}_{column}"
            : $"IX_{table}_{column}_{trimmed}";
    }

    /// <summary>The JSON document property's name from a lambda (<c>d =&gt; d.Doc</c>).</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="jsonProperty">The property lambda.</param>
    /// <returns>The property name.</returns>
    private static string PropertyName<TEntity>(Expression<Func<TEntity, object?>> jsonProperty)
    {
        var body = jsonProperty.Body is UnaryExpression { NodeType: ExpressionType.Convert } unary
            ? unary.Operand
            : jsonProperty.Body;
        if (body is MemberExpression member)
        {
            return member.Member.Name;
        }

        throw new ArgumentException(
            "HasJsonIndex needs a property reference (d => d.Doc).", nameof(jsonProperty));
    }
}
