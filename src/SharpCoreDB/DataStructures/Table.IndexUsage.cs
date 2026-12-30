// <copyright file="Table.IndexUsage.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System.Collections.Concurrent;

/// <summary>
/// Per-index usage counters for <c>information_schema.index_usage</c> and <c>PRAGMA index_usage</c> (issue #933).
/// <para>
/// The engine's access paths are per column (one hash index in <c>registeredIndexes</c>, one B-tree in
/// <c>_btreeManager</c>), so a lookup is credited to every catalogue index whose leading key column is the looked-up
/// column — and the primary-key lookup path credits the key's own index rows. The counters live on the table handle:
/// they start at zero on open and are never persisted (spec D1/D5 of 011-index-usage-redundancy).
/// </para>
/// </summary>
public partial class Table
{
    private readonly ConcurrentDictionary<string, IndexUsageCounter> indexUsage = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Storage row reads made by an index access path — the measured half of the covering-index acceptance.</summary>
    private long indexRowReads;

    /// <summary>Point lookups answered from a covering index's payload without reading the row.</summary>
    private long coveredIndexReads;

    /// <summary>
    /// Leading key column of every catalogue index → the catalogue index names served by the engine access path on that
    /// column. Built lazily, dropped when an index definition is registered or removed so the next lookup rebuilds it.
    /// </summary>
    private volatile Dictionary<string, string[]>? catalogueIndexNamesByLeadingColumn;

    /// <summary>
    /// The primary key's own catalogue index names. Kept separately from <see cref="catalogueIndexNamesByLeadingColumn"/>
    /// because <see cref="IndexCatalog.DescribeWithKey"/> is the catalogue reader and rebuilding the PK name list on
    /// every indexed point read allocated ~504 B/op (spec 019 T007). The array is created once and replaced only by
    /// <see cref="InvalidateIndexUsageMap"/>; it is never mutated after publishing.
    /// </summary>
    private volatile string[]? primaryKeyIndexNames;

    /// <summary>Counts a point lookup served by the index access path on <paramref name="column"/> (spec FR-1).</summary>
    /// <param name="column">The looked-up column, as the query named it.</param>
    /// <param name="rowsReturned">The number of index positions the lookup produced.</param>
    internal void RecordIndexSeek(string? column, long rowsReturned) =>
        this.RecordIndexUsage(column, isScan: false, rowsReturned);

    /// <summary>Counts a range scan served by the B-tree index access path on <paramref name="column"/> (spec FR-1).</summary>
    /// <param name="column">The scanned column, as the query named it.</param>
    /// <param name="rowsReturned">The number of index positions the scan produced.</param>
    internal void RecordIndexScan(string? column, long rowsReturned) =>
        this.RecordIndexUsage(column, isScan: true, rowsReturned);

    /// <summary>
    /// Counts a point lookup served by one named catalogue index that is not the engine's per-column access path —
    /// a JSON path index (issue #957), whose buckets are keyed by a path rather than by a column value.
    /// </summary>
    /// <param name="indexName">The catalogue index name that answered.</param>
    /// <param name="rowsReturned">The number of index positions the lookup produced.</param>
    internal void RecordIndexNameSeek(string indexName, long rowsReturned)
    {
        if (string.IsNullOrEmpty(indexName))
        {
            return;
        }

        this.indexUsage.GetOrAdd(indexName, static _ => new IndexUsageCounter()).RecordSeek(rowsReturned);
    }

    /// <summary>
    /// Counts a point lookup served by the primary-key lookup path, crediting the key's own index rows whatever the key
    /// column is called (spec D5).
    /// </summary>
    /// <param name="rowsReturned">The number of index positions the lookup produced.</param>
    internal void RecordPrimaryKeySeek(long rowsReturned)
    {
        if (this.PrimaryKeyIndex < 0 || this.PrimaryKeyIndex >= this.Columns.Count)
        {
            return;
        }

        var names = this.ResolveCatalogueIndexNames(includePrimaryKey: true);
        if (names is null)
        {
            return;
        }

        foreach (var indexName in names)
        {
            this.indexUsage.GetOrAdd(indexName, static _ => new IndexUsageCounter()).RecordSeek(rowsReturned);
        }
    }

    /// <inheritdoc />
    public IndexUsageSnapshot GetIndexUsage(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        return this.indexUsage.TryGetValue(indexName, out var counter) ? counter.Snapshot() : IndexUsageSnapshot.None;
    }

    /// <summary>Drops the cached column→index-name map and PK name list so the next lookup rebuilds them from the definitions.</summary>
    private void InvalidateIndexUsageMap()
    {
        this.catalogueIndexNamesByLeadingColumn = null;
        this.primaryKeyIndexNames = null;
    }

    /// <summary>
    /// Storage row reads performed by an index access path since this handle was opened (issue #932): the counter the
    /// covered-read acceptance is measured with.
    /// </summary>
    internal long IndexRowReads => Interlocked.Read(ref this.indexRowReads);

    /// <summary>
    /// Point lookups answered from a covering index's payload without reading the row (issue #932).
    /// </summary>
    internal long CoveredIndexReads => Interlocked.Read(ref this.coveredIndexReads);

    /// <summary>Counts one storage row read made by an index access path (issue #932).</summary>
    internal void RecordIndexRowRead() => Interlocked.Increment(ref this.indexRowReads);

    /// <summary>Counts one point lookup answered from a covering index's payload (issue #932).</summary>
    internal void RecordCoveredIndexRead() => Interlocked.Increment(ref this.coveredIndexReads);

    private void RecordIndexUsage(string? column, bool isScan, long rowsReturned)
    {
        if (string.IsNullOrEmpty(column))
        {
            return;
        }

        var names = this.ResolveCatalogueIndexNames(includePrimaryKey: false, column);
        if (names is null)
        {
            return;
        }

        foreach (var indexName in names)
        {
            var counter = this.indexUsage.GetOrAdd(indexName, static _ => new IndexUsageCounter());
            if (isScan)
            {
                counter.RecordScan(rowsReturned);
            }
            else
            {
                counter.RecordSeek(rowsReturned);
            }
        }
    }

    private string[]? ResolveCatalogueIndexNames(bool includePrimaryKey, string? column = null)
    {
        if (includePrimaryKey)
        {
            var pkNames = this.primaryKeyIndexNames;
            if (pkNames is null)
            {
                SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordIndexUsageCacheMiss();
                pkNames = PrimaryKeyIndexNames(this);
                this.primaryKeyIndexNames = pkNames;
            }
            else
            {
                SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordIndexUsageCacheHit();
            }

            return pkNames;
        }

        var map = this.catalogueIndexNamesByLeadingColumn;
        if (map is null)
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordIndexUsageCacheMiss();
            map = BuildCatalogueIndexNamesByLeadingColumn(this);
            this.catalogueIndexNamesByLeadingColumn = map;
        }
        else
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordIndexUsageCacheHit();
        }

        return column is not null && map.TryGetValue(column, out var names) ? names : null;
    }

    /// <summary>
    /// The catalogue index names served by an engine access path per leading column: the first row of every
    /// <see cref="IndexCatalog.DescribeWithKey"/> index name (its leading key column). One read of the catalogue, only
    /// on the first indexed lookup of a handle.
    /// </summary>
    private static Dictionary<string, string[]> BuildCatalogueIndexNamesByLeadingColumn(Table table)
    {
        var byColumn = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (indexName, columnName, _, _) in IndexCatalog.DistinctIndexes(table))
        {
            if (string.IsNullOrEmpty(columnName))
            {
                continue;
            }

            if (!byColumn.TryGetValue(columnName, out var names))
            {
                names = [];
                byColumn[columnName] = names;
            }

            names.Add(indexName);
        }

        var map = new Dictionary<string, string[]>(byColumn.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (columnName, names) in byColumn)
        {
            map[columnName] = [.. names];
        }

        return map;
    }

    /// <summary>The index names of the primary key's own catalogue rows (one key column, or the composite key's name).</summary>
    private static string[] PrimaryKeyIndexNames(Table table)
    {
        var names = new List<string>(1);
        foreach (var (indexName, _, _, _, isPrimaryKey) in IndexCatalog.DescribeWithKey(table))
        {
            if (isPrimaryKey && !names.Contains(indexName, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(indexName);
            }
        }

        return [.. names];
    }
}
