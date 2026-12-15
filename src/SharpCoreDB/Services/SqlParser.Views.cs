// <copyright file="SqlParser.Views.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// SqlParser partial class for view DDL operations:
/// CREATE VIEW, CREATE MATERIALIZED VIEW, DROP VIEW.
///
/// Views are virtual tables defined by a SELECT query.
/// Querying a view rewrites the query against the base definition.
/// <para>
/// <c>MATERIALIZED</c> is accepted, stored and reported, but it does <b>not</b> precompute anything: a materialized view
/// is a plain view with the flag set, re-executed for every query, and there is no <c>REFRESH</c> statement. That is the
/// documented semantics rather than an omission — the caching that the flag implies was never implemented, and the
/// catalogue must not claim otherwise. See <see cref="ViewInfo.IsMaterialized"/>.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// In-memory registry of view definitions, keyed by name.
    /// <para>
    /// Per parser, and therefore per database: a database owns exactly one <see cref="SqlParser"/> (both storage
    /// layouts cache their shared instance), so a view created in one database is not listed by another — it used to
    /// be a <c>static</c> dictionary, which leaked one tenant's views into every other database's catalog in server
    /// mode (issue #570).
    /// </para>
    /// <para>
    /// The registry is persisted with the database's catalog — in the metadata document for directory storage, in the
    /// <c>sys:catalog</c> block for single-file storage — and re-seeded through
    /// <see cref="RegisterPersistedView"/> when the parser is created, so a view survives a reopen. It used to be
    /// in memory only, which is why the metadata route a client opens per call never saw a view.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, ViewDefinition> _views = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _viewLock = new();

    /// <summary>
    /// Executes CREATE VIEW or CREATE MATERIALIZED VIEW statement.
    /// Syntax: CREATE [MATERIALIZED] VIEW name AS SELECT ...
    /// </summary>
    private void ExecuteCreateView(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create view in readonly mode");

        bool materialized = parts[1].Equals("MATERIALIZED", StringComparison.OrdinalIgnoreCase);
        // CREATE VIEW name AS ... or CREATE MATERIALIZED VIEW name AS ...
        int nameIdx = materialized ? 3 : 2;

        if (parts.Length <= nameIdx)
            throw new ArgumentException("View name is required");

        // `IF NOT EXISTS` was not skipped, so the view was registered under the name `IF` and `SELECT … FROM <view>`
        // then answered "Table <view> does not exist" — found while building the sample database (issue #676 item 8).
        bool ifNotExists = false;
        if (parts.Length > nameIdx + 2 &&
            parts[nameIdx].Equals("IF", StringComparison.OrdinalIgnoreCase) &&
            parts[nameIdx + 1].Equals("NOT", StringComparison.OrdinalIgnoreCase) &&
            parts[nameIdx + 2].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            ifNotExists = true;
            nameIdx += 3;
            if (parts.Length <= nameIdx)
                throw new ArgumentException("View name is required");
        }

        var viewName = parts[nameIdx];
        if (ifNotExists && TryGetView(viewName) is not null)
        {
            return;
        }

        // Find the AS keyword
        var asIdx = sql.IndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
        if (asIdx < 0)
            throw new ArgumentException("CREATE VIEW requires AS clause with a SELECT query");

        var selectQuery = sql[(asIdx + 4)..].Trim().TrimEnd(';');
        if (!selectQuery.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("View definition must be a SELECT statement");

        // `MATERIALIZED` is a declared hint, not a performed optimization: the engine stores the definition and re-runs
        // it for every query. Caching was never implemented — nothing ever read the cached rows, because the query path
        // always rewrites from the definition — so computing them at CREATE was pure cost, and it also made
        // `CREATE MATERIALIZED VIEW` execute and validate the query: a view over a table that does not exist yet was
        // refused here, where SQLite accepts it. The flag is still stored, persisted and reported, and
        // ViewInfo.IsMaterialized documents exactly that.
        var view = new ViewDefinition(viewName, selectQuery, materialized);

        lock (_viewLock)
        {
            _views[viewName] = view;
        }
    }

    /// <summary>
    /// Executes DROP VIEW statement with optional IF EXISTS clause.
    /// Syntax: DROP VIEW [IF EXISTS] view_name
    /// </summary>
    private void ExecuteDropView(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop view in readonly mode");

        // ✅ Detect IF EXISTS clause
        bool ifExists = false;
        int nameIndex = 2;
        
        if (parts.Length >= 5 && parts[2].Equals("IF", StringComparison.OrdinalIgnoreCase)
            && parts[3].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            ifExists = true;
            nameIndex = 4;
        }

        if (nameIndex >= parts.Length)
            throw new ArgumentException("View name is required");

        var name = parts[nameIndex].TrimEnd(';');
        lock (_viewLock)
        {
            if (!_views.Remove(name))
            {
                if (!ifExists)
                    throw new InvalidOperationException($"View '{name}' does not exist");
                // IF EXISTS: silently skip if view doesn't exist
            }
        }
        
        wal?.Log(sql);
    }

    /// <summary>
    /// Attempts to resolve a table name to a view definition.
    /// Called from SELECT handling to transparently expand views.
    /// </summary>
    internal ViewDefinition? TryGetView(string name)
    {
        lock (_viewLock)
        {
            return _views.TryGetValue(name, out var v) ? v : null;
        }
    }

    /// <summary>
    /// Registers a view that came from persisted metadata rather than from <c>CREATE VIEW</c>.
    /// <para>
    /// Deliberately not routed through <see cref="ExecuteCreateView"/>: restoring a catalog is not DDL, so it must work
    /// on a read-only database, it must not re-evaluate a materialized view's query at open time, and it must not
    /// reject a definition whose base table is missing — SQLite keeps such a view in its schema and fails the query.
    /// </para>
    /// </summary>
    /// <param name="name">The view name.</param>
    /// <param name="selectQuery">The <c>SELECT</c> statement that defines the view.</param>
    /// <param name="isMaterialized">Whether the view was declared <c>MATERIALIZED</c>.</param>
    internal void RegisterPersistedView(string name, string selectQuery, bool isMaterialized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectQuery);

        lock (_viewLock)
        {
            _views[name] = new ViewDefinition(name, selectQuery, isMaterialized);
        }
    }

    /// <summary>
    /// Gets a snapshot of the registered view definitions, ordered by name, so a metadata reader can describe them
    /// without holding the registry lock while it builds records (issue #570).
    /// </summary>
    /// <returns>The view definitions, ordered by name.</returns>
    internal IReadOnlyList<ViewDefinition> GetRegisteredViews()
    {
        lock (_viewLock)
        {
            return [.. _views.Values.OrderBy(static view => view.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Gets all registered view names.
    /// </summary>
    public IReadOnlyList<string> GetViewNames()
    {
        lock (_viewLock)
        {
            return [.. _views.Keys];
        }
    }

    /// <summary>
    /// Checks if a view exists by name.
    /// </summary>
    public bool ViewExists(string name)
    {
        lock (_viewLock)
        {
            return _views.ContainsKey(name);
        }
    }
}

/// <summary>
/// In-memory definition of a database view (virtual table).
/// </summary>
/// <param name="Name">View name.</param>
/// <param name="SelectQuery">The SELECT query that defines the view.</param>
/// <param name="IsMaterialized">Whether results are pre-computed and cached.</param>
public sealed record ViewDefinition(string Name, string SelectQuery, bool IsMaterialized)
{
    /// <summary>
    /// Cached results for materialized views — <b>reserved</b>: nothing populates or reads this member. A view declared
    /// <c>MATERIALIZED</c> is stored as its definition and re-executed for every query
    /// (<c>CREATE MATERIALIZED VIEW</c> is the same registration as <c>CREATE VIEW</c> plus the flag); precomputing was
    /// never implemented, so the catalogue reports the flag as declared rather than implying that a cached snapshot
    /// exists.
    /// </summary>
    public List<Dictionary<string, object>>? CachedResults { get; init; }

    /// <summary>
    /// Gets or sets when the materialized view was last refreshed — <b>reserved</b>, like <see cref="CachedResults"/>:
    /// there is no refresh, so it stays <see langword="null"/>.
    /// </summary>
    public DateTime? LastRefresh { get; init; }
}
