// <copyright file="VectorKeySetFilter.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

/// <summary>
/// A filtered vector query whose predicate has already been reduced to a key set (issue #965): the row keys the
/// <c>WHERE</c> clause matched.
/// </summary>
/// <remarks>
/// <para>
/// The engine hands the optimizer the <em>row keys</em>, because that is what a SQL predicate can be resolved to
/// without touching the vector index; the optimizer owns the index's id space (its id → row-key map, issue #962) and
/// turns the keys into the ids the index's filter is written over. Keeping the type here is what lets the core
/// assembly describe a filtered query without referencing <c>SharpCoreDB.VectorSearch</c>.
/// </para>
/// <para>
/// Only a predicate that reduces to a set of rows — <c>col = literal</c> or <c>col IN (…)</c> over an indexed column
/// — becomes one of these. Everything else keeps the scan, because post-filtering a limited top-k drops matching
/// rows instead of fetching more of them.
/// </para>
/// </remarks>
public sealed class VectorKeySetFilter
{
    /// <summary>
    /// Initializes a new <see cref="VectorKeySetFilter"/>.
    /// </summary>
    /// <param name="columnName">The column the predicate matched, named for the explain plan.</param>
    /// <param name="rowKeys">The row keys (primary key values) of the rows the predicate matched; may be empty.</param>
    /// <exception cref="ArgumentNullException"><paramref name="columnName"/> or <paramref name="rowKeys"/> is null.</exception>
    public VectorKeySetFilter(string columnName, IReadOnlyCollection<object> rowKeys)
    {
        ArgumentNullException.ThrowIfNull(columnName);
        ArgumentNullException.ThrowIfNull(rowKeys);
        ColumnName = columnName;
        RowKeys = rowKeys;
    }

    /// <summary>Gets the column the predicate filtered on.</summary>
    public string ColumnName { get; }

    /// <summary>
    /// Gets the row keys the predicate matched. An empty set is a legitimate filter — the predicate matches no row,
    /// and the filtered answer is the empty one.
    /// </summary>
    public IReadOnlyCollection<object> RowKeys { get; }
}
