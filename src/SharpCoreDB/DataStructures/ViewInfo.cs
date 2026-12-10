// <copyright file="ViewInfo.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// Describes a view for metadata discovery (issue #570: the object explorer could only list tables, because the
/// metadata contract had no record for anything else).
/// <para>
/// The definition is the <c>SELECT</c> the view was created with, and the columns are derived from it statically by
/// <see cref="Services.SqlViewColumns"/> — the query is never executed to describe it. A view is persisted with the
/// database's catalogue (the <c>catalog</c> key in the directory metadata document, the <c>sys:catalog</c> block for
/// single-file storage) and re-seeded into the parser when it is created, so a reopened database reports it again.
/// </para>
/// </summary>
public sealed record ViewInfo
{
    /// <summary>View name.</summary>
    public required string Name { get; init; }

    /// <summary>The <c>SELECT</c> the view is defined by, without its trailing semicolon.</summary>
    public required string Definition { get; init; }

    /// <summary>
    /// Whether the view was declared <c>MATERIALIZED</c>.
    /// <para>
    /// A <b>declared</b> flag, not a runtime promise: the engine stores the definition and re-runs it for every query, so
    /// no result is ever cached and there is no <c>REFRESH</c> statement. Reported as declared because that is what the
    /// DDL said — a client that needs precomputed results should materialize them into a table.
    /// </para>
    /// </summary>
    public bool IsMaterialized { get; init; }

    /// <summary>
    /// The view's columns, derived from its projection: a plain column keeps its base type, an expression keeps its
    /// alias (or its own text), and <c>*</c> expands to the base table's columns. Empty when the definition cannot
    /// be read statically (a join, a subquery, an unresolvable source).
    /// </summary>
    public IReadOnlyList<ColumnInfo> Columns { get; init; } = [];
}
