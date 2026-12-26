// <copyright file="CoveringPayload.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// The payload of one covering index — a declared <c>CREATE INDEX … INCLUDE (…)</c> whose index entry carries the
/// included column values beside the row position, so a covered lookup or range scan answers without reading the row
/// (issue #932).
/// <para>
/// The payload is derived data: it is populated by the same index build that fills the positions, refreshed by the
/// writes that change an included value, dropped by the writes that drop the entry, and never persisted (the catalogue
/// holds the definition; a reopen rebuilds the index). An entry is keyed by the row's <b>storage position</b>, which is
/// what both engine indexes return — the hash index's <c>LookupPositions</c> and the B-tree's <c>FindRange</c> — so one
/// payload shape serves both. The payload columns are the <c>INCLUDE</c> columns, the key column and the primary key
/// column(s): a covered row is complete on its own, and the primary key is the witness that the entry is current.
/// </para>
/// <para>
/// A read that finds a returned position without an entry must fall back to the row-reading path, which is why
/// <see cref="TryBuildRows"/> answers <see langword="false"/> instead of skipping.
/// </para>
/// </summary>
internal sealed class CoveringPayload
{
    /// <summary>The payload columns in declaration order (the <c>INCLUDE</c> columns plus the key and primary key).</summary>
    private readonly string[] columns;

    /// <summary>One entry per indexed row: the row's storage position → the captured column values.</summary>
    private readonly Dictionary<long, object?[]> entries = [];

    /// <summary>Initializes the payload of one covering index.</summary>
    /// <param name="indexName">The declared index name (for diagnostics).</param>
    /// <param name="columns">The payload columns, in the order they are captured.</param>
    internal CoveringPayload(string indexName, string[] columns)
    {
        this.IndexName = indexName;
        this.columns = columns;
    }

    /// <summary>Gets the declared index name this payload belongs to.</summary>
    internal string IndexName { get; }

    /// <summary>
    /// Whether this payload stores <paramref name="column"/>: an update that sets it must refresh the payload entry,
    /// because the value lives in the index entry as well as in the row.
    /// </summary>
    /// <param name="column">The column the statement sets.</param>
    /// <returns><see langword="true"/> when the payload carries the column.</returns>
    internal bool Carries(string column) => this.columns.Contains(column, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether every column of <paramref name="requiredColumns"/> is answered by this payload.
    /// </summary>
    /// <param name="requiredColumns">The columns the statement asks for.</param>
    /// <returns><see langword="true"/> when the payload covers the projection.</returns>
    internal bool Covers(IReadOnlyList<string> requiredColumns)
    {
        foreach (var required in requiredColumns)
        {
            if (!this.columns.Contains(required, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Captures — or refreshes — the payload of one row. A row that does not carry every payload column stores no
    /// entry, so its position stays without a payload and a covered read falls back to the row read.
    /// </summary>
    /// <param name="row">The row being indexed.</param>
    /// <param name="position">The row's storage position.</param>
    internal void Add(Dictionary<string, object> row, long position)
    {
        var values = new object?[this.columns.Length];
        for (int i = 0; i < this.columns.Length; i++)
        {
            if (!row.TryGetValue(this.columns[i], out var value))
            {
                return;
            }

            values[i] = value;
        }

        this.entries[position] = values;
    }

    /// <summary>Drops one position's entry (that row's index entry left the index, or the row was deleted).</summary>
    /// <param name="position">The row position.</param>
    internal void Remove(long position) => this.entries.Remove(position);

    /// <summary>Drops every entry (the index was cleared, rebuilt or disposed).</summary>
    internal void Clear() => this.entries.Clear();

    /// <summary>
    /// Builds the result rows of a covered read from the payload, in the order of <paramref name="positions"/>.
    /// <para>
    /// Returns <see langword="false"/> — never a partial answer — when the projection is not covered or when any of the
    /// positions has no entry: the caller then falls back to the row-reading path, which owns the exact semantics.
    /// </para>
    /// </summary>
    /// <param name="positions">The positions the index returned, in index order.</param>
    /// <param name="requiredColumns">The columns the statement asks for.</param>
    /// <param name="rows">The answered rows, one per position, when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the payload answered the read.</returns>
    internal bool TryBuildRows(
        IReadOnlyList<long> positions,
        IReadOnlyList<string> requiredColumns,
        out List<Dictionary<string, object>> rows)
    {
        rows = [];
        if (positions.Count == 0 || !this.Covers(requiredColumns))
        {
            return false;
        }

        var built = new List<Dictionary<string, object>>(positions.Count);
        foreach (var position in positions)
        {
            if (!this.entries.TryGetValue(position, out var values))
            {
                return false; // a returned position without a payload entry: the row path decides
            }

            built.Add(this.BuildRow(values));
        }

        rows = built;
        return true;
    }

    private Dictionary<string, object> BuildRow(object?[] values)
    {
        var row = new Dictionary<string, object>(this.columns.Length + 1, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < this.columns.Length; i++)
        {
            row[this.columns[i]] = values[i]!;
        }

        return row;
    }
}
