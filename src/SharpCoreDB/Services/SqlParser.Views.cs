// <copyright file="SqlParser.Views.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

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

    /// <summary>The trailing <c>WITH [LOCAL|CASCADED] CHECK OPTION</c> of a view definition.</summary>
    private static readonly Regex ViewCheckOptionRegex = new(
        @"\s+WITH\s+(?:(?:LOCAL|CASCADED)\s+)?CHECK\s+OPTION\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Executes CREATE VIEW or CREATE MATERIALIZED VIEW statement.
    /// Syntax: CREATE [MATERIALIZED] VIEW name AS SELECT ...
    /// </summary>
    private void ExecuteCreateView(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create view in readonly mode");

        EnsureMvccDdlExclusive("CREATE VIEW");

        // Keywords and identifiers are read from the statement text: a quoted view name ("v one", [v], `v`) is one
        // token and names the same view as its bare spelling (issue #778).
        var text = sql.AsSpan();
        var materialized = false;
        if (SqlIdentifierScanner.TrySkipKeyword(text, 0, "CREATE", out int cursor)
            && SqlIdentifierScanner.TrySkipKeyword(text, cursor, "MATERIALIZED", out int afterMaterialized))
        {
            materialized = true;
            cursor = afterMaterialized;
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "VIEW", out cursor))
            throw new ArgumentException("View name is required");

        // `IF NOT EXISTS` was not skipped, so the view was registered under the name `IF` and `SELECT … FROM <view>`
        // then answered "Table <view> does not exist" — found while building the sample database (issue #676 item 8).
        var ifNotExists = TrySkipKeywordSequence(text, cursor, ["IF", "NOT", "EXISTS"], out int afterIfNotExists);
        if (ifNotExists)
        {
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out var viewName, out int afterViewName))
            throw new ArgumentException("View name is required");

        if (ifNotExists && TryGetView(viewName) is not null)
        {
            return;
        }

        // An optional `(column, …)` list between the view name and AS renames the projection's columns.
        List<string>? declaredColumns = TryReadViewColumnList(text, ref afterViewName);

        // Find the AS keyword that starts the view definition, after the name (and its optional column list).
        if (!SqlIdentifierScanner.TrySkipKeyword(text, afterViewName, "AS", out int afterAs))
            throw new ArgumentException("CREATE VIEW requires AS clause with a SELECT query");

        var selectQuery = sql[afterAs..].Trim().TrimEnd(';');
        bool withCheckOption = false;
        var checkOption = ViewCheckOptionRegex.Match(selectQuery);
        if (checkOption.Success)
        {
            withCheckOption = true;
            selectQuery = selectQuery[..checkOption.Index].TrimEnd();
        }

        // A view's query may start with a WITH clause, as in SQLite (CREATE VIEW v AS WITH c AS (…) SELECT … FROM c).
        if (!selectQuery.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !Regex.IsMatch(selectQuery, @"^WITH\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new ArgumentException("View definition must be a SELECT statement");

        // `MATERIALIZED` is a declared hint, not a performed optimization: the engine stores the definition and re-runs
        // it for every query. Caching was never implemented — nothing ever read the cached rows, because the query path
        // always rewrites from the definition — so computing them at CREATE was pure cost, and it also made
        // `CREATE MATERIALIZED VIEW` execute and validate the query: a view over a table that does not exist yet was
        // refused here, where SQLite accepts it. The flag is still stored, persisted and reported, and
        // ViewInfo.IsMaterialized documents exactly that.
        var view = new ViewDefinition(viewName, selectQuery, materialized, declaredColumns, withCheckOption);

        ViewDefinition? previousView;
        lock (_viewLock)
        {
            _views.TryGetValue(viewName, out previousView);
            _views[viewName] = view;
        }

        // Issue #974 follow-up (D1): a CREATE VIEW inside an open transaction joins it — ROLLBACK removes the view
        // again (or puts back the one it replaced), as SQLite undoes it.
        if (this.Database is { IsBatchUpdateActive: true } createViewTransaction)
        {
            DdlTransactionLog.For(createViewTransaction).Record(undo: () =>
            {
                lock (_viewLock)
                {
                    if (previousView is null)
                    {
                        _views.Remove(viewName);
                    }
                    else
                    {
                        _views[viewName] = previousView;
                    }
                }
            });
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

        EnsureMvccDdlExclusive("DROP VIEW");

        // Read from the statement text, like DROP TABLE: "v", [v], `v` and a quoted name with a space resolve the
        // same view the (bare) definition is keyed by (issue #778).
        if (!TryReadDdlObjectName(sql, ["DROP", "VIEW"], ["IF", "EXISTS"], out var name, out bool ifExists))
            throw new ArgumentException("View name is required");

        bool dropped;
        ViewDefinition? removedView;
        lock (_viewLock)
        {
            dropped = _views.Remove(name, out removedView);
        }

        if (!dropped)
        {
            if (!ifExists)
                throw new InvalidOperationException($"View '{name}' does not exist");
            // IF EXISTS: silently skip if view doesn't exist
        }
        else if (this.Database is { IsBatchUpdateActive: true } dropViewTransaction && removedView is not null)
        {
            // Issue #974 follow-up (D1): a DROP VIEW inside an open transaction joins it — ROLLBACK puts the view back.
            var restore = removedView;
            DdlTransactionLog.For(dropViewTransaction).Record(undo: () =>
            {
                lock (_viewLock)
                {
                    _views[name] = restore;
                }
            });
        }

        wal?.Log(sql);
    }

    /// <summary>
    /// Removes a view from the registry without running DDL (issue #974 follow-up, D1): the single-file layout's
    /// undo of a <c>CREATE VIEW</c> goes through here, then rewrites its catalog block.
    /// </summary>
    /// <param name="name">The view's name.</param>
    /// <returns><see langword="true"/> when the view was registered.</returns>
    internal bool RemoveViewForUndo(string name)
    {
        lock (_viewLock)
        {
            return _views.Remove(name);
        }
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
    internal void RegisterPersistedView(
        string name,
        string selectQuery,
        bool isMaterialized,
        IReadOnlyList<string>? columns = null,
        bool withCheckOption = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectQuery);

        lock (_viewLock)
        {
            _views[name] = new ViewDefinition(name, selectQuery, isMaterialized, columns, withCheckOption);
        }
    }

    /// <summary>Reads an optional parenthesised view column list, advancing <paramref name="cursor"/> past its ')'.</summary>
    private static List<string>? TryReadViewColumnList(ReadOnlySpan<char> text, ref int cursor)
    {
        int at = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        if (at >= text.Length || text[at] != '(')
        {
            return null;
        }

        var columns = new List<string>();
        int scan = at + 1;
        while (true)
        {
            if (!TryReadDdlIdentifier(text, scan, out var columnName, out int afterColumn))
            {
                throw new ArgumentException("Invalid view column list.");
            }

            columns.Add(columnName);
            scan = SqlIdentifierScanner.SkipWhitespace(text, afterColumn);
            if (scan < text.Length && text[scan] == ',')
            {
                scan++;
                continue;
            }

            if (scan < text.Length && text[scan] == ')')
            {
                cursor = scan + 1;
                return columns;
            }

            throw new ArgumentException("Invalid view column list.");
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
public sealed record ViewDefinition(
    string Name,
    string SelectQuery,
    bool IsMaterialized)
{
    /// <summary>
    /// Gets the optional declared view column list, or <see langword="null"/> when the view declares none.
    /// <para>
    /// An init-only property rather than a primary-constructor parameter: the 3-argument constructor and its
    /// 3-argument <c>Deconstruct</c> are the shipped public API (2.3.14). Widening the record's primary constructor
    /// removed both from the assembly metadata, which ApiCompat reported as CP0002 in the pack job.
    /// </para>
    /// </summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Gets whether the view was declared <c>WITH [LOCAL|CASCADED] CHECK OPTION</c>.</summary>
    public bool WithCheckOption { get; init; }

    /// <summary>
    /// Creates a view definition that also carries its declared column list and check-option flag.
    /// </summary>
    /// <param name="name">View name.</param>
    /// <param name="selectQuery">The SELECT query that defines the view.</param>
    /// <param name="isMaterialized">Whether the view was declared <c>MATERIALIZED</c>.</param>
    /// <param name="columns">The optional declared view column list, or <see langword="null"/>.</param>
    /// <param name="withCheckOption">Whether the view was declared <c>WITH [LOCAL|CASCADED] CHECK OPTION</c>.</param>
    public ViewDefinition(
        string name,
        string selectQuery,
        bool isMaterialized,
        IReadOnlyList<string>? columns,
        bool withCheckOption)
        : this(name, selectQuery, isMaterialized)
    {
        Columns = columns;
        WithCheckOption = withCheckOption;
    }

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
