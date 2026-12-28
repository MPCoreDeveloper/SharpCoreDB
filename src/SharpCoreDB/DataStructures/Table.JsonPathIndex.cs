// <copyright file="Table.JsonPathIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Threading;
using SharpCoreDB.Services;

/// <summary>
/// The JSON path indexes of a table (issue #957, SQL/JSON tier 4): the derived half of a
/// <c>CREATE JSON INDEX name ON table(column) FOR ('$.path')</c> declaration.
/// <para>
/// A declaration is a persisted <see cref="PersistedIndexDto"/> of kind <see cref="PersistedIndexDto.JsonKind"/>; its
/// data is never persisted — like a hash or B-tree index it is derived from the rows. It is built lazily from the rows
/// and stamped with the table's mutation counters (<c>_cachedRowCount</c>/<c>_updatedRowCount</c>/
/// <c>_deletedRowCount</c>, which every write path already maintains), so a row that is inserted, updated or deleted
/// makes the next lookup rebuild the index instead of answering from a bucket that no longer matches the table. A
/// malformed document in the column makes the index decline: the query then takes the general scan, which raises the
/// JSON error the tier-0 functions raise.
/// </para>
/// </summary>
public partial class Table
{
    /// <summary>The derived, in-memory state per declared JSON path index name.</summary>
    private readonly Dictionary<string, JsonPathIndexState> jsonPathIndexes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Guards <see cref="jsonPathIndexes"/>.</summary>
    private readonly Lock _jsonPathIndexLock = new();

    /// <summary>
    /// One derived JSON path index: the path it keys and, per value key, the rows that hold that value there.
    /// </summary>
    /// <param name="Column">The indexed column, as the table spells it.</param>
    /// <param name="CanonicalPath">The canonical text of the indexed path.</param>
    /// <param name="Signature">The mutation counters the buckets were built against.</param>
    /// <param name="Buckets">Value key → the rows whose extracted value has that key.</param>
    /// <param name="Unusable">Whether a row's document is not well-formed JSON, so the index must not answer.</param>
    private sealed record JsonPathIndexState(
        string Column,
        string CanonicalPath,
        (long Rows, long Updated, long Deleted) Signature,
        Dictionary<string, List<Dictionary<string, object>>> Buckets,
        bool Unusable);

    /// <summary>
    /// Whether this table declares a JSON path index — the gate a SELECT pays before it reads its WHERE for a path
    /// predicate (issue #957). A table that declares none answers <see langword="false"/> after one lock and one list
    /// walk, with nothing allocated.
    /// </summary>
    internal bool HasJsonPathIndex
    {
        get
        {
            lock (this._indexDefinitionLock)
            {
                foreach (var definition in this.registeredIndexDefinitions)
                {
                    if (definition.Kind == PersistedIndexDto.JsonKind && !string.IsNullOrWhiteSpace(definition.Path))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The rows a JSON path predicate on <paramref name="column"/> can match, answered from the declared JSON path
    /// index on that exact path — a lookup in the index rather than a scan of the table (issue #957).
    /// <para>
    /// Returns <see langword="false"/> when the table declares no JSON index on exactly that path, or when the index
    /// cannot be trusted for this table's rows (a malformed document in the column): the caller then scans and
    /// evaluates the predicate itself, so the answer is always the right one.
    /// </para>
    /// </summary>
    /// <param name="column">The column the predicate reads.</param>
    /// <param name="path">The JSON path the predicate names.</param>
    /// <param name="constant">The constant the predicate is an equality against.</param>
    /// <param name="rows">The candidate rows, when the index answered.</param>
    /// <returns><see langword="true"/> when the index answered with the candidate rows.</returns>
    internal bool TrySelectJsonPathCandidates(
        string column,
        string path,
        object constant,
        out List<Dictionary<string, object>> rows)
    {
        rows = [];
        var definition = this.FindJsonPathDefinition(column, path);
        if (definition is null)
        {
            return false;
        }

        var state = this.GetJsonPathIndexState(definition);
        if (state is null || state.Unusable)
        {
            return false;
        }

        var keys = new List<string>(2);
        JsonIndexKey.AddConstantKeys(constant, keys);

        var candidates = new List<Dictionary<string, object>>();
        foreach (var key in keys)
        {
            if (state.Buckets.TryGetValue(key, out var bucket))
            {
                candidates.AddRange(bucket);
            }
        }

        // The declaration that answered is the one whose usage counter moves, so information_schema.index_usage and
        // PRAGMA index_usage report the index as used (the #933 views, one counter per catalogue index).
        this.RecordIndexNameSeek(definition.Name!, candidates.Count);
        rows = candidates;
        return true;
    }

    /// <summary>
    /// The declared JSON path index of this table that indexes <paramref name="column"/> at <paramref name="path"/>.
    /// </summary>
    /// <param name="column">The column the predicate reads.</param>
    /// <param name="path">The path the predicate names.</param>
    /// <returns>The definition, or <see langword="null"/> when no JSON index covers that column and path.</returns>
    private PersistedIndexDto? FindJsonPathDefinition(string column, string path)
    {
        if (CanonicalPathOrNull(path) is not { } canonical)
        {
            return null;
        }

        foreach (var definition in this.RegisteredIndexDefinitions)
        {
            if (definition is not { Kind: PersistedIndexDto.JsonKind, Name: { Length: > 0 } } ||
                definition.Columns is not { Count: 1 } columns ||
                !columns[0].Equals(column, StringComparison.OrdinalIgnoreCase) ||
                CanonicalPathOrNull(definition.Path) is not { } declared)
            {
                continue;
            }

            if (string.Equals(declared, canonical, StringComparison.Ordinal))
            {
                return definition;
            }
        }

        return null;
    }

    /// <summary>The canonical text of a JSON path, or <see langword="null"/> when the text is not a JSON path.</summary>
    /// <param name="path">The path text.</param>
    /// <returns>The canonical path, or <see langword="null"/>.</returns>
    private static string? CanonicalPathOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return JsonSqlFunctions.CanonicalizePath(path);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The derived index for a declaration, rebuilt when the table's rows changed since it was built.
    /// </summary>
    /// <param name="definition">The declaration.</param>
    /// <returns>The state, or <see langword="null"/> when the declaration cannot be served (a dropped column).</returns>
    private JsonPathIndexState? GetJsonPathIndexState(PersistedIndexDto definition)
    {
        if (definition.Name is not { Length: > 0 } name ||
            CanonicalPathOrNull(definition.Path) is not { } canonicalPath ||
            definition.Columns is not { Count: 1 } columns)
        {
            return null;
        }

        int ordinal = this.Columns.FindIndex(c => c.Equals(columns[0], StringComparison.OrdinalIgnoreCase));
        if (ordinal < 0)
        {
            return null;
        }

        var column = this.Columns[ordinal];
        var signature = this.CurrentDataSignature();

        lock (this._jsonPathIndexLock)
        {
            if (this.jsonPathIndexes.TryGetValue(name, out var cached) &&
                string.Equals(cached.CanonicalPath, canonicalPath, StringComparison.Ordinal) &&
                string.Equals(cached.Column, column, StringComparison.Ordinal) &&
                cached.Signature == signature)
            {
                return cached;
            }

            var built = this.BuildJsonPathIndex(column, canonicalPath, signature);
            this.jsonPathIndexes[name] = built;
            return built;
        }
    }

    /// <summary>
    /// Builds a JSON path index from the table's rows: every row filed under the keys of the value its indexed column
    /// holds at the path.
    /// </summary>
    /// <param name="column">The indexed column, as the table spells it.</param>
    /// <param name="canonicalPath">The canonical text of the indexed path.</param>
    /// <param name="signature">The mutation counters the build is stamped with.</param>
    /// <returns>The built index.</returns>
    private JsonPathIndexState BuildJsonPathIndex(
        string column, string canonicalPath, (long Rows, long Updated, long Deleted) signature)
    {
        var steps = JsonSqlFunctions.ParsePath(canonicalPath);
        var buckets = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
        var keys = new List<string>(2);
        bool unusable = false;

        foreach (var row in this.Select(where: null, orderBy: null, asc: true, noEncrypt: false))
        {
            if (!row.TryGetValue(column, out var document))
            {
                continue;
            }

            keys.Clear();
            if (JsonSqlFunctions.TryExtractIndexValue(document, steps, out var value, out bool malformed))
            {
                JsonIndexKey.AddRowValueKeys(value, keys);
            }
            else if (malformed)
            {
                // The predicate would raise SQLite's "malformed JSON" for this row; a narrowed candidate set would
                // skip it and swallow the error, so the index declines and the query scans (issue #957).
                unusable = true;
                break;
            }

            foreach (var key in keys)
            {
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = [];
                    buckets[key] = bucket;
                }

                bucket.Add(row);
            }
        }

        return new JsonPathIndexState(column, canonicalPath, signature, buckets, unusable);
    }

    /// <summary>
    /// The table's mutation stamp: the row, update and delete counters every write path already maintains. A write
    /// that changes a row changes at least one of them, which is what makes a cached JSON path index detect it.
    /// </summary>
    /// <returns>The current stamp.</returns>
    private (long Rows, long Updated, long Deleted) CurrentDataSignature() => (
        Interlocked.Read(ref this._cachedRowCount),
        Interlocked.Read(ref this._updatedRowCount),
        Interlocked.Read(ref this._deletedRowCount));

    /// <summary>Drops the derived state of one JSON path index — a declaration that was dropped or replaced.</summary>
    /// <param name="indexName">The index name.</param>
    private void InvalidateJsonPathIndex(string indexName)
    {
        lock (this._jsonPathIndexLock)
        {
            this.jsonPathIndexes.Remove(indexName);
        }
    }

    /// <summary>
    /// Drops every derived JSON path index, so the next lookup rebuilds them from the rows (issue #957). Called from
    /// the write paths that rewrite a row without moving the table's mutation counters — an in-place UPDATE — which
    /// the counters alone cannot detect. A table that declares no JSON path index does nothing.
    /// </summary>
    internal void InvalidateJsonPathIndexes()
    {
        lock (this._jsonPathIndexLock)
        {
            if (this.jsonPathIndexes.Count > 0)
            {
                this.jsonPathIndexes.Clear();
            }
        }
    }
}
