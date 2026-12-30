// <copyright file="CachedQueryPlan.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Services;

/// <summary>
/// Represents a cached query execution plan for prepared statements.
/// </summary>
public record CachedQueryPlan(string Sql, string[] Parts)
{
    /// <summary>
    /// Lazily-populated pre-parsed simple point-lookup plan used by the v2 zero-reparse fast path.
    /// Null until the first execution attempts detection.
    /// </summary>
    internal SimpleSelectPlan? SimpleSelect { get; set; }

    /// <summary>
    /// Whether <see cref="Sql"/> names one of the connection-scoped functions/server-side tokens
    /// (<c>CHANGES</c>, <c>LAST_INSERT_ROWID</c>, <c>LASTVAL</c>, <c>VALUE FOR</c>, <c>NEXTVAL</c>,
    /// <c>CURRVAL</c>, <c>SETVAL</c>). Computed once from the SQL text by
    /// <see cref="SqlScalarExpression.TextUsesConnectionScopedFunctions"/> — the same seven case-insensitive
    /// substring checks <c>UseConnection</c> used to run on every execution — so a cached execution pays only a
    /// bool read. The PostgreSQL/T-SQL profile part of the decision stays in the parser (it is per-handle, not
    /// per-plan).
    /// </summary>
    internal bool UsesConnectionScopedFunctions { get; } = SqlScalarExpression.TextUsesConnectionScopedFunctions(Sql);
}
