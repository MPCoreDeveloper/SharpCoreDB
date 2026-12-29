// <copyright file="Table.CoveringIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// Covering-index payload wiring for <see cref="Table"/> (issue #932): a declared index with <c>INCLUDE</c> columns
/// registers a <see cref="CoveringPayload"/> on the engine index of its leading key column (the hash index or the
/// B-tree, whichever the definition declared), and a covered point lookup or range scan answers from that payload
/// without reading the row.
/// </summary>
public partial class Table
{
    /// <summary>The payloads per leading key column — one per declared index with <c>INCLUDE</c> columns.</summary>
    private readonly Dictionary<string, List<CoveringPayload>> coveringPayloadsByColumn = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Guards <see cref="coveringPayloadsByColumn"/>.</summary>
    private readonly Lock coveringPayloadLock = new();

    /// <summary>Whether any B-tree of this table carries a covering payload (the cheap gate of the capture path).</summary>
    private bool hasBTreeCoveringPayload;

    /// <summary>
    /// Registers the payload of a declared index that lists <c>INCLUDE</c> columns (issue #932): it drops the loaded
    /// hash index of the leading key column (the next use rebuilds it with the payload) and hands the payload to the
    /// B-tree of that column when one exists.
    /// </summary>
    /// <param name="definition">The index definition, with its <c>IncludedColumns</c>.</param>
    /// <param name="keyColumn">The definition's leading key column.</param>
    internal void AttachCoveringPayload(PersistedIndexDto definition, string keyColumn)
    {
        if (definition.IncludedColumns is not { Count: > 0 } included || string.IsNullOrWhiteSpace(definition.Name))
        {
            return;
        }

        var columns = new List<string>();
        foreach (var column in included)
        {
            AddPayloadColumn(columns, column);
        }

        // The key column and the primary key column(s) travel with the payload (spec D6): the B-tree answers with
        // positions only, so the key's value must come from the payload, and the primary key is the witness that the
        // entry is current — the same reason SQL Server includes the clustering key in a nonclustered index.
        AddPayloadColumn(columns, keyColumn);
        foreach (var ordinal in MetadataProjection.KeyOrdinals(this, out _))
        {
            if (ordinal >= 0 && ordinal < this.Columns.Count)
            {
                AddPayloadColumn(columns, this.Columns[ordinal]);
            }
        }

        if (columns.Count == 0)
        {
            return;
        }

        var payload = new CoveringPayload(definition.Name, [.. columns]);
        lock (this.coveringPayloadLock)
        {
            if (!this.coveringPayloadsByColumn.TryGetValue(keyColumn, out var list))
            {
                list = [];
                this.coveringPayloadsByColumn[keyColumn] = list;
            }

            list.RemoveAll(existing => existing.IndexName.Equals(definition.Name, StringComparison.OrdinalIgnoreCase));
            list.Add(payload);
        }

        this.DropLoadedHashIndex(keyColumn);
        this.AttachCoveringPayloadToBTree(keyColumn);
    }

    /// <summary>Drops every payload registered for one column (the index was removed or the table was cleared).</summary>
    /// <param name="column">The leading key column.</param>
    internal void RemoveCoveringPayloads(string column)
    {
        lock (this.coveringPayloadLock)
        {
            this.coveringPayloadsByColumn.Remove(column);
        }
    }

    /// <summary>
    /// Answers a covered point lookup from the payload (issue #932): the equality predicate on
    /// <paramref name="column"/> and a projection of <paramref name="requiredColumn"/> only, both covered by a declared
    /// index whose entry carries the payload.
    /// </summary>
    /// <param name="column">The looked-up column (the index's leading key column).</param>
    /// <param name="value">The compared value.</param>
    /// <param name="requiredColumn">The single column the statement projects.</param>
    /// <param name="results">The answered rows when the method returns <see langword="true"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the lookup was answered (or decided: no matching row); <see langword="false"/> when
    /// the caller must take the row-reading path.
    /// </returns>
    internal bool TrySelectCoveredPointLookup(
        string column, object value, string requiredColumn, out List<Dictionary<string, object>> results)
    {
        results = [];
        if (!this.HasCoveringPayloads(column) || this.PrimaryKeyIndex < 0 || this._pkIndexStale)
        {
            // No payload, or no current-version witness: the row-reading path owns the answer. A stale primary-key
            // index (deferred deletes, spec D5) cannot prove an entry is current, so the payload is not trusted.
            return false;
        }

        var colIdx = this.Columns.IndexOf(column);
        if (colIdx < 0)
        {
            return false;
        }

        // Mirrors the hash-index route: only a binary collation column has exact-match index lookups.
        if (this.ColumnTypes[colIdx] == DataType.String)
        {
            var collation = colIdx < this.ColumnCollations.Count ? this.ColumnCollations[colIdx] : CollationType.Binary;
            if (collation != CollationType.Binary)
            {
                return false;
            }
        }

        this.rwLock.EnterUpgradeableReadLock();
        try
        {
            if (!this.registeredIndexes.ContainsKey(column))
            {
                return false;
            }

            EnsureIndexLoaded(column);
            if (!this.hashIndexes.TryGetValue(column, out var hashIndex) || !hashIndex.HasCoveringPayload)
            {
                return false;
            }

            if (!TryConvertSimpleWhereKey(value?.ToString() ?? string.Empty, this.ColumnTypes[colIdx], out var key))
            {
                return false; // a literal that needs SQLite's affinity rules: the row-reading path owns the answer
            }

            var positions = hashIndex.LookupPositions(key);
            this.RecordIndexSeek(column, positions.Count);
            if (positions.Count == 0)
            {
                return true;
            }

            for (int i = 0; i < positions.Count; i++)
            {
                if (IsPendingTombstone(positions[i]))
                {
                    return false; // deleted in the open transaction: the row path owns the decision
                }
            }

            if (!hashIndex.TryGetCoveredRows(positions, [requiredColumn], out var covered))
            {
                return false;
            }

            for (int i = 0; i < covered.Count; i++)
            {
                if (!IsCurrentRecordVersion(covered[i], positions[i]))
                {
                    return false; // a superseded or deleted record: the row path decides (spec D5)
                }
            }

            this.RecordCoveredIndexRead();
            results = covered;
            return true;
        }
        finally
        {
            this.rwLock.ExitUpgradeableReadLock();
        }
    }

    /// <summary>
    /// Drops the covering payload entries of deleted rows (issue #932) — called by the delete core even when the index
    /// maintenance is deferred, so a covered read can never answer for a tombstoned record. The hash payloads and the
    /// B-tree payloads of the table are both dropped, by the deleted rows' storage positions.
    /// </summary>
    /// <param name="recordsToDelete">The storage positions and rows being deleted.</param>
    private void DropDeletedCoveringPayloads(List<(long storagePosition, Dictionary<string, object> row)> recordsToDelete)
    {
        foreach (var kvp in this.hashIndexes)
        {
            if (!kvp.Value.HasCoveringPayload || !this.loadedIndexes.Contains(kvp.Key))
            {
                continue;
            }

            foreach (var (position, _) in recordsToDelete)
            {
                kvp.Value.DropCoveringPayload(position);
            }
        }

        if (!this.hasBTreeCoveringPayload)
        {
            return;
        }

        foreach (var host in this.BTreeCoveringIndexes())
        {
            foreach (var (position, _) in recordsToDelete)
            {
                host.DropCoveringPayload(position);
            }
        }
    }

    /// <summary>
    /// Whether an UPDATE that sets <paramref name="column"/> must refresh a covering payload (issue #932): the included
    /// columns live in the index entry as well as in the row, so a statement that names one is an index-touching update
    /// — the same gate <c>UpdateTouchesAnyLoadedIndex</c> applies to the indexed key column.
    /// </summary>
    /// <param name="column">The column the statement sets.</param>
    /// <returns><see langword="true"/> when a loaded covering index carries the column.</returns>
    internal bool UpdateTouchesCoveringPayload(string column)
    {
        lock (this.coveringPayloadLock)
        {
            foreach (var (keyColumn, payloads) in this.coveringPayloadsByColumn)
            {
                if (!this.hashIndexes.ContainsKey(keyColumn) &&
                    this._btreeManager?.GetIndex(keyColumn) is not ICoveringIndex { HasCoveringPayload: true })
                {
                    continue;
                }

                foreach (var payload in payloads)
                {
                    if (payload.Carries(column))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Refreshes the B-tree covering payloads of a row that was updated in place (issue #932): the row moved nothing, so
    /// the entry at <paramref name="position"/> is rewritten with the updated values.
    /// </summary>
    /// <param name="row">The updated row.</param>
    /// <param name="position">The row's storage position (unchanged by an in-place update).</param>
    private void RefreshBTreeCoveringPayloads(Dictionary<string, object> row, long position)
    {
        if (!this.hasBTreeCoveringPayload)
        {
            return;
        }

        foreach (var host in this.BTreeCoveringIndexes())
        {
            host.AddCoveringPayload(row, position);
        }
    }

    /// <summary>Hands the registered payloads of a column to its B-tree, when the table has one on that column.</summary>
    private void AttachCoveringPayloadToBTree(string column)
    {
        if (this._btreeManager?.GetIndex(column) is not ICoveringIndex host)
        {
            return;
        }

        foreach (var payload in this.CoveringPayloadsFor(column))
        {
            host.RegisterCoveringPayload(payload);
        }

        if (host.HasCoveringPayload)
        {
            this.hasBTreeCoveringPayload = true;
        }
    }

    /// <summary>The B-trees of this table that carry a covering payload.</summary>
    private IEnumerable<ICoveringIndex> BTreeCoveringIndexes()
    {
        if (this._btreeManager is null)
        {
            yield break;
        }

        List<string> columns;
        lock (this.coveringPayloadLock)
        {
            columns = [.. this.coveringPayloadsByColumn.Keys];
        }

        foreach (var column in columns)
        {
            if (this._btreeManager.GetIndex(column) is ICoveringIndex { HasCoveringPayload: true } host)
            {
                yield return host;
            }
        }
    }

    /// <summary>
    /// Answers a covered range scan from a B-tree payload (issue #932): a range predicate on the indexed column
    /// (<c>BETWEEN</c>, <c>&gt;=</c>, <c>&gt;</c>, <c>&lt;=</c>, <c>&lt;</c>) and a projection the payload covers.
    /// </summary>
    /// <param name="where">The WHERE clause text.</param>
    /// <param name="requiredColumns">Every column the statement's select list names.</param>
    /// <param name="results">The answered rows in index (key) order when the method returns <see langword="true"/>.</param>
    /// <returns>
    /// <see langword="true"/> when the scan was answered (or decided: no matching row); <see langword="false"/> when the
    /// caller must take the row-reading path.
    /// </returns>
    internal bool TrySelectCoveredRangeScan(
        string? where, IReadOnlyList<string> requiredColumns, out List<Dictionary<string, object>> results)
    {
        results = [];
        if (!this.hasBTreeCoveringPayload || this.PrimaryKeyIndex < 0 || this._pkIndexStale ||
            string.IsNullOrWhiteSpace(where) || requiredColumns.Count == 0 ||
            !TryParseRangeWhereClause(where, out var column, out var start, out var end))
        {
            return false;
        }

        var colIdx = this.Columns.IndexOf(column);
        if (colIdx < 0)
        {
            return false;
        }

        // Mirrors the B-tree route: a string column is only range-scanned under binary collation.
        if (this.ColumnTypes[colIdx] == DataType.String)
        {
            var collation = colIdx < this.ColumnCollations.Count ? this.ColumnCollations[colIdx] : CollationType.Binary;
            if (collation != CollationType.Binary)
            {
                return false;
            }
        }

        var btreeIndex = GetBTreeIndex(column);
        if (btreeIndex is not ICoveringIndex { HasCoveringPayload: true } host)
        {
            return false;
        }

        var startKey = ParseValueForBTreeLookup(start, this.ColumnTypes[colIdx]);
        var endKey = ParseValueForBTreeLookup(end, this.ColumnTypes[colIdx]);
        if (startKey is null || endKey is null)
        {
            return false;
        }

        this.rwLock.EnterReadLock();
        try
        {
            var positions = new List<long>();
            foreach (var position in btreeIndex.FindRange(startKey, endKey))
            {
                positions.Add(position);
            }

            this.RecordIndexScan(column, positions.Count);
            if (positions.Count == 0)
            {
                return true;
            }

            for (int i = 0; i < positions.Count; i++)
            {
                if (IsPendingTombstone(positions[i]))
                {
                    return false; // deleted in the open transaction: the row path owns the decision
                }
            }

            if (!host.TryGetCoveringRows(positions, requiredColumns, out var covered))
            {
                return false;
            }

            var filtered = new List<Dictionary<string, object>>(covered.Count);
            for (int i = 0; i < covered.Count; i++)
            {
                if (!IsCurrentRecordVersion(covered[i], positions[i]))
                {
                    return false; // a superseded or deleted record: the row path decides (spec D5)
                }

                if (EvaluateWhere(covered[i], where))
                {
                    filtered.Add(covered[i]);
                }
            }

            this.RecordCoveredIndexRead();
            results = filtered;
            return true;
        }
        finally
        {
            this.rwLock.ExitReadLock();
        }
    }

    /// <summary>Adds a payload column once, keeping the table's declared spelling and skipping unknown columns.</summary>
    private void AddPayloadColumn(List<string> columns, string column)
    {
        if (string.IsNullOrWhiteSpace(column) ||
            columns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var declared = this.Columns.FirstOrDefault(existing => existing.Equals(column, StringComparison.OrdinalIgnoreCase));
        if (declared is not null)
        {
            columns.Add(declared);
        }
    }

    private bool HasCoveringPayloads(string column)
    {
        lock (this.coveringPayloadLock)
        {
            return this.coveringPayloadsByColumn.TryGetValue(column, out var list) && list.Count > 0;
        }
    }

    private CoveringPayload[] CoveringPayloadsFor(string column)
    {
        lock (this.coveringPayloadLock)
        {
            return this.coveringPayloadsByColumn.TryGetValue(column, out var list) ? [.. list] : [];
        }
    }

    /// <summary>Drops the loaded hash index of a column so the next lookup rebuilds it with its payloads.</summary>
    private void DropLoadedHashIndex(string column)
    {
        this.rwLock.EnterWriteLock();
        try
        {
            this.hashIndexes.Remove(column);
            this.loadedIndexes.Remove(column);
            this.staleIndexes.Remove(column);
            this._indexReadyCache.TryRemove(column, out _);
        }
        finally
        {
            this.rwLock.ExitWriteLock();
        }
    }
}
