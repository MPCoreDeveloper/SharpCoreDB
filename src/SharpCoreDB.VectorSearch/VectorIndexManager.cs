// <copyright file="VectorIndexManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch;

using System.Collections.Concurrent;
using System.Globalization;
using SharpCoreDB.Interfaces;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;
using SharpCoreDB.VectorSearch.Storage;

/// <summary>
/// Manages live <see cref="IVectorIndex"/> instances for all vector-indexed columns.
/// Indexes are built on demand (lazy) or explicitly via <see cref="BuildIndex"/>.
/// Thread-safe: concurrent reads are lock-free, builds are serialized via <see cref="Lock"/>.
/// </summary>
public sealed class VectorIndexManager : IDisposable
{
    /// <summary>
    /// The dimensionality a build falls back to when neither the data nor the column declaration names one
    /// (<c>VECTOR</c> with no size argument, or a table that keeps no CREATE text): the OpenAI embedding size.
    /// Issue #1056 finding 2 — this used to be the answer for a declared <c>VECTOR(n)</c> column that was still empty.
    /// </summary>
    internal const int DefaultDimensions = 1536;

    private readonly ConcurrentDictionary<string, IVectorIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ArtifactManifest> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _buildLock = new();

    /// <summary>
    /// The row key (the primary key value, or the hidden <c>_rowid</c> of a keyless table) of every index id, per index
    /// (issue #962). The id a search reports is a row's position in one read; the key is what turns the hit into that
    /// row — <see cref="ITable.FindByPrimaryKey"/> — instead of materialising the whole table to index into it.
    /// </summary>
    private readonly ConcurrentDictionary<string, object[]> _rowKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly VectorSearchOptions _options;

    /// <summary>
    /// The row-key map entry of a row that was removed (issue #963): the key slot stays where it is — ids are positions,
    /// so removing it would shift every id after it — but no id refers to that row any more, so the slot is never
    /// resolved to a row and never counted as a row the index holds.
    /// </summary>
    private static readonly object RemovedRowKey = new();

    /// <summary>
    /// Compares row keys the way one table's key column does, not the way the CLR's boxed values do (issue #963): a
    /// primary key read back out of storage is a <see cref="long"/> while the same key on an inserted row is an
    /// <see cref="int"/> or a <see cref="string"/>, and <c>object.Equals</c> calls those different rows. The key's
    /// canonical text (<see cref="Convert.ToString(object, IFormatProvider)"/>, invariant culture) is what both sides
    /// agree on.
    /// </summary>
    private sealed class RowKeyComparer : IEqualityComparer<object>
    {
        /// <summary>Gets the shared comparer.</summary>
        public static RowKeyComparer Instance { get; } = new();

        /// <inheritdoc />
        public new bool Equals(object? x, object? y) =>
            string.Equals(KeyText(x), KeyText(y), StringComparison.Ordinal);

        /// <inheritdoc />
        public int GetHashCode(object obj) => KeyText(obj).GetHashCode(StringComparison.Ordinal);

        /// <summary>Renders one row key as the text both sides of a comparison agree on.</summary>
        /// <param name="key">The key value.</param>
        /// <returns>The canonical text, or the empty string for a missing key.</returns>
        private static string KeyText(object? key) => key switch
        {
            null => string.Empty,
            DBNull => string.Empty,
            string text => text,
            _ => Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty,
        };
    }

    /// <summary>Serialises the row-key map mutations and the index writes that go with them (issue #963).</summary>
    private readonly Lock _rowWriteLock = new();

    /// <summary>
    /// The indexes whose id → row-key map is no longer the order the build read the rows in (issue #963): a write appended
    /// an id, reused one or marked one removed.
    /// </summary>
    /// <remarks>
    /// While the ids are still the build order, the map is what a restore reads out of the table anyway, so the payload
    /// stays the bare graph the engine codecs produce (issue #961). Once a write has moved the id space, the map has to
    /// travel with the graph — otherwise a restored index would resolve the wrong rows, or none.
    /// </remarks>
    private readonly ConcurrentDictionary<string, byte> _driftedRowKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The database this manager's indexes belong to, or <see langword="null"/> for the process-wide manager.
    /// </summary>
    /// <remarks>
    /// Keys used to be <c>table:column</c> only, and the manager is a DI singleton — so two databases that both declared an
    /// index on <c>docs.embedding</c> shared one entry, and a persisted artifact could be restored into the wrong database's
    /// context. A scope makes the keys per database without changing the public key shape for the unscoped manager.
    /// </remarks>
    private readonly string? _scope;

    /// <summary>
    /// Initializes a new <see cref="VectorIndexManager"/> with the given options.
    /// </summary>
    /// <param name="options">Vector search configuration.</param>
    public VectorIndexManager(VectorSearchOptions options)
        : this(options, scope: null)
    {
    }

    private VectorIndexManager(VectorSearchOptions options, string? scope)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _scope = string.IsNullOrWhiteSpace(scope) ? null : scope;
    }

    /// <summary>
    /// Creates a manager whose indexes are scoped to one database.
    /// </summary>
    /// <param name="databaseScope">A stable identity for the database — its path.</param>
    /// <returns>A manager that keys its indexes per database.</returns>
    public VectorIndexManager CreateScoped(string databaseScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseScope);
        return new VectorIndexManager(_options, databaseScope);
    }

    /// <summary>Gets the number of live indexes.</summary>
    public int IndexCount => _indexes.Count;

    /// <summary>Gets the total estimated memory usage of all indexes in bytes.</summary>
    public long TotalMemoryBytes => _indexes.Values.Sum(idx => idx.EstimatedMemoryBytes);

    /// <summary>
    /// Gets a live index for the given table and column, or null if none exists.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <returns>The live index, or null.</returns>
    public IVectorIndex? GetIndex(string tableName, string columnName)
    {
        var key = MakeKey(tableName, columnName);
        return _indexes.TryGetValue(key, out var index) ? index : null;
    }

    /// <summary>
    /// Checks whether an index exists for the given table and column.
    /// </summary>
    public bool HasIndex(string tableName, string columnName)
        => _indexes.ContainsKey(MakeKey(tableName, columnName));

    /// <summary>Gets the number of retained content-verified manifests.</summary>
    public int ManifestCount => _manifests.Count;

    /// <summary>
    /// Gets the canonical manifest retained for a content-verified build, or null when the option is
    /// off or the index was not built. The manifest is the one the build self-verified.
    /// </summary>
    public ArtifactManifest? GetManifest(string tableName, string columnName)
        => _manifests.TryGetValue(MakeKey(tableName, columnName), out ArtifactManifest? manifest)
            ? manifest
            : null;

    /// <summary>
    /// Gets the canonical manifest bytes (the document whose SHA-256 is the artifact id), or null
    /// when no content-verified manifest is retained for the index.
    /// </summary>
    public byte[]? SerializeManifest(string tableName, string columnName)
        => GetManifest(tableName, columnName)?.CanonicalBytes();

    /// <summary>
    /// Verifies the live index against the manifest retained at build time. Returns null when no
    /// content-verified manifest exists; otherwise the build result (Success or a failure).
    /// </summary>
    public BuildResult? VerifyIndex(string tableName, string columnName)
    {
        string key = MakeKey(tableName, columnName);
        if (!_manifests.TryGetValue(key, out ArtifactManifest? manifest))
        {
            return null;
        }

        return _indexes.TryGetValue(key, out IVectorIndex? index) && index is IVerifiableIndex verifiable
            ? verifiable.Verify(manifest)
            : null;
    }

    /// <summary>
    /// Builds a vector index by reading all existing vector data from the table.
    /// If an index already exists for this column, it is replaced.
    /// </summary>
    /// <param name="table">The table containing vector data.</param>
    /// <param name="tableName">The table name (for registry keying).</param>
    /// <param name="columnName">The VECTOR column containing float[] or byte[] data.</param>
    /// <param name="indexType">The index type to build.</param>
    /// <param name="config">Optional HNSW config (uses defaults from options if null).</param>
    /// <returns>The built index.</returns>
    /// <remarks>
    /// The signature this overload keeps is the one every caller compiled against before issue #960: a DiskANN
    /// configuration is passed through the overload beside it, not by an optional parameter here — an added optional
    /// parameter would have replaced the method and broken a consumer built against the earlier package.
    /// </remarks>
    public IVectorIndex BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        VectorIndexType indexType,
        HnswConfig? config = null) =>
        this.BuildIndex(table, tableName, columnName, indexType, config, diskAnn: null);

    /// <summary>
    /// Builds a vector index with explicit HNSW and DiskANN configuration — the DiskANN side is the
    /// <c>USING DISKANN ( … )</c> parameter list (issue #960).
    /// </summary>
    /// <param name="table">The table containing vector data.</param>
    /// <param name="tableName">The table name (for registry keying).</param>
    /// <param name="columnName">The VECTOR column containing float[] or byte[] data.</param>
    /// <param name="indexType">The index type to build.</param>
    /// <param name="config">Optional HNSW config (uses defaults from options if null).</param>
    /// <param name="diskAnn">
    /// Optional DiskANN graph parameters — the <c>USING DISKANN ( … )</c> knobs (issue #960) — used instead of the
    /// <see cref="VectorSearchOptions"/> defaults when the index type is <see cref="VectorIndexType.DiskAnn"/>. The
    /// dimensionality is filled in from the data whatever the caller passed.
    /// </param>
    /// <returns>The built index.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="diskAnn"/> was given for an index type that is not DiskANN.
    /// </exception>
    public IVectorIndex BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        VectorIndexType indexType,
        HnswConfig? config,
        DiskAnnConfig? diskAnn)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        if (diskAnn is not null && indexType != VectorIndexType.DiskAnn)
        {
            throw new ArgumentException(
                $"DiskANN parameters only apply to a DISKANN index — this build asks for {indexType}",
                nameof(diskAnn));
        }

        var key = MakeKey(tableName, columnName);

        lock (_buildLock)
        {
            return BuildIndexLocked(key, table, columnName, indexType, config, diskAnn);
        }
    }

    /// <summary>
    /// Builds the index under <see cref="_buildLock"/>: replace the old one, read the rows, populate and publish.
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="table">The table containing vector data.</param>
    /// <param name="columnName">The VECTOR column.</param>
    /// <param name="indexType">The index type to build.</param>
    /// <param name="config">Optional HNSW config.</param>
    /// <param name="diskAnn">Optional DiskANN parameters (issue #960).</param>
    /// <returns>The built index.</returns>
    private IVectorIndex BuildIndexLocked(
        string key,
        ITable table,
        string columnName,
        VectorIndexType indexType,
        HnswConfig? config,
        DiskAnnConfig? diskAnn)
    {
        // Dispose old index if replacing
        if (_indexes.TryRemove(key, out var oldIndex))
        {
            oldIndex.Dispose();
        }

        _manifests.TryRemove(key, out _);

        // Read all rows to determine dimensions and populate the index. The hidden storage columns come along so each
        // row's key can be recorded beside its id (issue #962).
        var rows = table.SelectIncludingRowId(null, null, true, false);
        int dimensions = DetectDimensions(table, rows, columnName);

        var index = CreateIndex(indexType, dimensions, config, diskAnn);
        Populate(index, rows, columnName, dimensions);
        _indexes[key] = index;
        RememberRowKeys(key, table, rows);
        PublishVerifiedManifest(key, index, indexType);

        return index;
    }

    /// <summary>
    /// Records (or drops) the id → row-key map of an index: the primary key value when the table has one, otherwise the
    /// hidden <c>_rowid</c> of a keyless single-file table. A table without a usable key records no map, and the
    /// optimizer then declines the query so it scans — never guesses a row from a position (issue #962).
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="table">The table the rows came from.</param>
    /// <param name="rows">The rows in build order, hidden storage columns included.</param>
    private void RememberRowKeys(string key, ITable table, List<Dictionary<string, object>> rows)
    {
        // A map read back in build order is the order the graph's ids carry, so nothing has drifted (issue #963).
        _driftedRowKeys.TryRemove(key, out _);
        if (BuildRowKeys(table, rows) is { } rowKeys)
        {
            _rowKeys[key] = rowKeys;
        }
        else
        {
            _rowKeys.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Reads the row key of every id the build assigned: the key column's value, or <see langword="null"/> when the
    /// table has no key column or a row has no value for it.
    /// </summary>
    /// <param name="table">The table the rows came from.</param>
    /// <param name="rows">The rows in build order.</param>
    /// <returns>The key of each id, or <see langword="null"/> when the rows cannot be addressed by key.</returns>
    private static object[]? BuildRowKeys(ITable table, List<Dictionary<string, object>> rows)
    {
        int keyIndex = table.PrimaryKeyIndex;
        if (keyIndex < 0 || keyIndex >= table.Columns.Count)
        {
            return null;
        }

        var keyColumn = table.Columns[keyIndex];
        var keys = new object[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].TryGetValue(keyColumn, out var key) || key is null or DBNull)
            {
                return null;
            }

            keys[i] = key;
        }

        return keys;
    }

    /// <summary>
    /// Gets the row key an index id names (issue #962), or <see langword="false"/> when the index carries no map — a
    /// table without a key, or an index this manager did not build or restore.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column.</param>
    /// <param name="id">The index id a search result carries.</param>
    /// <param name="rowKey">The row key, when one is recorded.</param>
    /// <returns><see langword="true"/> when the id resolves to a recorded row key.</returns>
    internal bool TryGetRowKey(string tableName, string columnName, long id, out object rowKey)
    {
        rowKey = string.Empty;
        if (!_rowKeys.TryGetValue(MakeKey(tableName, columnName), out var keys) ||
            id < 0 ||
            id >= keys.LongLength ||
            ReferenceEquals(keys[id], RemovedRowKey))
        {
            return false;
        }

        rowKey = keys[id];
        return true;
    }

    /// <summary>
    /// Applies a row change to the live index (or indexes) of a table (issue #963): the row's key is translated to the
    /// index id the id → row-key map recorded for it — a key the map does not know is a new row and takes the next id —
    /// and the vector is written there.
    /// </summary>
    /// <param name="table">The table the row belongs to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="rowKey">The row's key, or <see langword="null"/> when the table names no row by key.</param>
    /// <param name="vectorOrNull">The row's value for one vector-indexed column, or <see langword="null"/> for none.</param>
    /// <remarks>
    /// Best-effort by design (constitution I): this never throws into the write path. Anything it cannot apply — a table
    /// it cannot name the row by, an index with no id → row-key map, an id space the map cannot address, an engine that
    /// refuses the vector — <b>drops</b> the live index, so the next query scans instead of answering from a graph that
    /// has fallen behind the table.
    /// </remarks>
    internal void ApplyRowChange(ITable table, string tableName, object? rowKey, object? vectorOrNull)
    {
        if (table is null || string.IsNullOrWhiteSpace(tableName))
        {
            return;
        }

        var indexes = IndexesOfTable(tableName);
        if (indexes.Count > 1)
        {
            // The hook carries one vector and no column name, so a table with several vector indexes cannot say which
            // graph the value belongs to. Writing it into the wrong one would answer with another column's neighbours —
            // so every index of that table goes and the queries scan instead.
            foreach (var (key, _) in indexes)
            {
                DropByKey(key);
            }

            return;
        }

        foreach (var (key, index) in indexes)
        {
            try
            {
                ApplyRowChangeToIndex(key, index, rowKey, vectorOrNull);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The engine refused the vector (a non-finite value, an unexpected id space): the graph can no longer be
                // trusted to answer for this table, so it goes. The write itself already succeeded and stays succeeded.
                DropByKey(key);
            }
        }
    }

    /// <summary>
    /// Applies a deleted row to the live index (or indexes) of a table (issue #963): the id the row-key map recorded for
    /// that key loses its vector, so a query stops returning a row that is gone.
    /// </summary>
    /// <param name="table">The table the row belonged to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="rowKey">The key of the deleted row, or <see langword="null"/> when the table names no row by key.</param>
    /// <remarks>
    /// Same best-effort posture as <see cref="ApplyRowChange"/>: an index that cannot apply the removal is dropped rather
    /// than left holding a row nobody can find.
    /// </remarks>
    internal void ApplyRowRemoval(ITable table, string tableName, object? rowKey)
    {
        if (table is null || string.IsNullOrWhiteSpace(tableName))
        {
            return;
        }

        foreach (var (key, index) in IndexesOfTable(tableName))
        {
            try
            {
                ApplyRowRemovalToIndex(key, index, rowKey);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DropByKey(key);
            }
        }
    }

    /// <summary>
    /// Reports whether the live index for a table and column still describes exactly the rows the table holds now, so a
    /// close can persist a graph the write path kept up to date (issue #963, T027).
    /// </summary>
    /// <param name="table">The table the index belongs to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column.</param>
    /// <returns><see langword="true"/> when the index is live and its row-key map covers exactly the table's keys.</returns>
    /// <remarks>
    /// The check is the one thing a graph can be held to without re-reading every vector: the set of keys the index knows
    /// must be the set of keys the table has. A write that never reached the index (a table no optimizer drives, a path
    /// the hook does not cover) changes that set and the artifact is discarded on close, exactly as it is when the
    /// recorded fingerprint no longer matches.
    /// </remarks>
    internal bool IsIndexInStep(ITable table, string tableName, string columnName)
    {
        if (table is null || string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        var key = MakeKey(tableName, columnName);
        if (!_indexes.ContainsKey(key) || !_rowKeys.TryGetValue(key, out var keys))
        {
            return false;
        }

        int keyIndex = table.PrimaryKeyIndex;
        if (keyIndex < 0 || keyIndex >= table.Columns.Count)
        {
            return false;
        }

        string keyColumn = table.Columns[keyIndex];
        var held = new HashSet<object>(RowKeyComparer.Instance);
        foreach (var entry in keys)
        {
            if (!ReferenceEquals(entry, RemovedRowKey) && entry is not null)
            {
                held.Add(entry);
            }
        }

        int seen = 0;
        foreach (var row in table.SelectIncludingRowId(null, null, true, false))
        {
            if (!row.TryGetValue(keyColumn, out var value) || value is null or DBNull || !held.Contains(value))
            {
                return false;
            }

            seen++;
        }

        return seen == held.Count;
    }

    /// <summary>
    /// Resolves the index ids whose recorded row key is one of <paramref name="rowKeys"/> (issue #965) — the id ↔
    /// row-key map read in the other direction, so a SQL predicate reduced to a key set can be handed to the index as
    /// the id predicate its filter is written over.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column.</param>
    /// <param name="rowKeys">The row keys the predicate matched.</param>
    /// <param name="ids">The index ids of those keys, when the index carries a map.</param>
    /// <returns>
    /// <see langword="true"/> when the index has a row-key map; <see langword="false"/> when it has none — a table
    /// without a key, or an index this manager did not build or restore — and the caller then scans rather than
    /// guess an id space.
    /// </returns>
    internal bool TryMapRowKeysToIds(
        string tableName, string columnName, IReadOnlyCollection<object> rowKeys, out HashSet<long> ids)
    {
        ids = [];
        if (!_rowKeys.TryGetValue(MakeKey(tableName, columnName), out var keys))
        {
            return false;
        }

        if (rowKeys.Count == 0)
        {
            return true;
        }

        var wanted = new HashSet<object>(rowKeys, RowKeyComparer.Instance);
        for (int id = 0; id < keys.LongLength; id++)
        {
            if (!ReferenceEquals(keys[id], RemovedRowKey) && wanted.Contains(keys[id]))
            {
                ids.Add(id);
            }
        }

        return true;
    }

    /// <summary>
    /// Translates one row change into the index write: find the row's id, give a new row the next id, then store or drop
    /// the vector at that id (issue #963).
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="index">The live index.</param>
    /// <param name="rowKey">The row's key.</param>
    /// <param name="vectorOrNull">The row's vector for the indexed column, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">The engine refused the vector.</exception>
    private void ApplyRowChangeToIndex(string key, IVectorIndex index, object? rowKey, object? vectorOrNull)
    {
        if (rowKey is null or DBNull)
        {
            // A row with no key cannot be named by the map, so the change cannot be applied: drop rather than guess.
            DropByKey(key);
            return;
        }

        if (!_rowKeys.TryGetValue(key, out var keys))
        {
            // No id → row-key map (a table without a key, or an index this manager never built): the ids the index holds
            // cannot be tied to rows, so there is no id space to write into.
            DropByKey(key);
            return;
        }

        bool hasVector = vectorOrNull is not null and not DBNull;
        float[]? vector = null;
        if (hasVector)
        {
            vector = CoerceToFloatArray(vectorOrNull!);
            if (vector.Length != index.Dimensions)
            {
                // The build skips a row whose vector does not fit the index (VectorIndexManager.Populate), so the write
                // path skips it too: the index then holds exactly the rows the build would have held.
                return;
            }
        }

        lock (_rowWriteLock)
        {
            long id = FindId(keys, rowKey);
            if (id < 0)
            {
                // A key the map does not know is a row the index never saw: it takes the next id, which is the slot the
                // appended key lands in.
                id = keys.LongLength;
                keys = AppendKey(key, keys, rowKey);
                if (!hasVector)
                {
                    // Nothing for the index to hold, but the map records the row so the key set keeps matching the
                    // table's and the artifact stays persistable.
                    return;
                }
            }
            else if (!hasVector)
            {
                // The row's vector is gone (a NULL embedding, or a column the update cleared): the index must stop
                // returning the row for a vector it no longer has.
                index.Remove(id);
                return;
            }
            else if (ReferenceEquals(keys[id], RemovedRowKey))
            {
                // The key came back (an INSERT of a key that was deleted): the id is reused, so the map says so again.
                keys = MarkLive(key, keys, id, rowKey);
            }

            if (id < 0 || id >= keys.LongLength)
            {
                DropByKey(key);
                return;
            }

            ReplaceVector(index, id, vector!);
        }
    }

    /// <summary>
    /// Translates one deleted row into the index removal: the id its key was mapped to loses its vector, and the map
    /// marks the row gone without shifting the ids after it (issue #963).
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="index">The live index.</param>
    /// <param name="rowKey">The key of the deleted row.</param>
    private void ApplyRowRemovalToIndex(string key, IVectorIndex index, object? rowKey)
    {
        if (rowKey is null or DBNull)
        {
            DropByKey(key);
            return;
        }

        if (!_rowKeys.TryGetValue(key, out var keys))
        {
            DropByKey(key);
            return;
        }

        lock (_rowWriteLock)
        {
            long id = FindId(keys, rowKey);
            if (id < 0)
            {
                // The map never knew this key, so no id of the index refers to the row: there is nothing to remove.
                return;
            }

            index.Remove(id);
            var updated = (object[])keys.Clone();
            updated[id] = RemovedRowKey;
            _rowKeys[key] = updated;
            _driftedRowKeys[key] = 0;
        }
    }

    /// <summary>
    /// Writes a vector at an index id, replacing whatever the id held — the engine-agnostic form the write path needs
    /// (issue #963).
    /// </summary>
    /// <param name="index">The live index.</param>
    /// <param name="id">The index id.</param>
    /// <param name="vector">The vector.</param>
    /// <exception cref="ArgumentException">The engine refused the vector.</exception>
    /// <remarks>
    /// HNSW refuses a second <c>Add</c> for an id it already holds (it would be two nodes under one id), so the old node
    /// goes first there; the exact scan and the Vamana graph overwrite the slot in place, and neither is made to pay for
    /// a tombstone it does not need.
    /// </remarks>
    private static void ReplaceVector(IVectorIndex index, long id, float[] vector)
    {
        if (index is HnswIndex)
        {
            index.Remove(id);
        }

        index.Add(id, vector);
    }

    /// <summary>Finds the id the row-key map recorded for a key, or -1 when the map does not know it.</summary>
    /// <param name="keys">The id → row-key map of one index.</param>
    /// <param name="rowKey">The row key to look for.</param>
    /// <returns>The id of the row, or -1.</returns>
    private static long FindId(object[] keys, object rowKey)
    {
        for (int id = 0; id < keys.LongLength; id++)
        {
            if (!ReferenceEquals(keys[id], RemovedRowKey) && RowKeyComparer.Instance.Equals(keys[id], rowKey))
            {
                return id;
            }
        }

        return -1;
    }

    /// <summary>
    /// Appends a row key to the map and returns the new array: a row's id is its slot in it, so the map grows by one id
    /// per new row (issue #963).
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="keys">The current map.</param>
    /// <param name="rowKey">The new row's key.</param>
    /// <returns>The map with the key appended.</returns>
    private object[] AppendKey(string key, object[] keys, object rowKey)
    {
        var updated = new object[keys.LongLength + 1];
        Array.Copy(keys, updated, keys.LongLength);
        updated[keys.LongLength] = rowKey;
        _rowKeys[key] = updated;
        _driftedRowKeys[key] = 0;
        return updated;
    }

    /// <summary>Marks an id of the map live again for a key that was deleted and has come back, and returns the new array.</summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="keys">The current map.</param>
    /// <param name="id">The id that is live again.</param>
    /// <param name="rowKey">The row's key.</param>
    /// <returns>The updated map.</returns>
    private object[] MarkLive(string key, object[] keys, long id, object rowKey)
    {
        var updated = (object[])keys.Clone();
        updated[id] = rowKey;
        _rowKeys[key] = updated;
        _driftedRowKeys[key] = 0;
        return updated;
    }

    /// <summary>
    /// The live indexes that belong to one table, with their registry keys (issue #963) — the set a row change is applied
    /// to.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The registry key and index of every live index of that table.</returns>
    private List<(string Key, IVectorIndex Index)> IndexesOfTable(string tableName)
    {
        var result = new List<(string, IVectorIndex)>();
        string prefix = (_scope is null ? string.Empty : _scope + "|") + tableName + ":";
        foreach (var (key, index) in _indexes)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                result.Add((key, index));
            }
        }

        return result;
    }

    /// <summary>Drops one index by its registry key — the "this graph can no longer be trusted" answer (issue #963).</summary>
    /// <param name="key">The registry key of the index.</param>
    private void DropByKey(string key)
    {
        _manifests.TryRemove(key, out _);
        _rowKeys.TryRemove(key, out _);
        _driftedRowKeys.TryRemove(key, out _);
        if (_indexes.TryRemove(key, out var index))
        {
            index.Dispose();
        }
    }

    /// <summary>
    /// Adds every vector of <paramref name="rows"/> whose length matches the index's dimensionality, with the row's
    /// position as its index id.
    /// </summary>
    /// <param name="index">The index to fill.</param>
    /// <param name="rows">The rows, in table order.</param>
    /// <param name="columnName">The VECTOR column.</param>
    /// <param name="dimensions">The dimensionality the index was built for.</param>
    private static void Populate(
        IVectorIndex index,
        List<Dictionary<string, object>> rows,
        string columnName,
        int dimensions)
    {
        long id = 0;
        foreach (var row in rows)
        {
            if (row.TryGetValue(columnName, out var val) && val is not null)
            {
                var vec = CoerceToFloatArray(val);
                if (vec.Length == dimensions)
                {
                    index.Add(id, vec);
                }
            }

            id++;
        }
    }

    /// <summary>
    /// Verifies and retains the canonical manifest when <see cref="VectorSearchOptions.UseContentVerifiedArtifacts"/> is
    /// on: the flag is not decoration — a build under it must produce a manifest and verify it before the index is
    /// published, and a failure is a failed build, not a warning.
    /// </summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="index">The just-built index.</param>
    /// <param name="indexType">The index type that was built.</param>
    private void PublishVerifiedManifest(string key, IVectorIndex index, VectorIndexType indexType)
    {
        if (!_options.UseContentVerifiedArtifacts)
        {
            return;
        }

        if (index is not IVerifiableIndex verifiable)
        {
            DiscardFailedBuild(key, index);
            throw new NotSupportedException(
                $"Vector index type {indexType} does not support content-verified artifacts");
        }

        ArtifactManifest manifest = verifiable.Manifest;
        BuildResult verification = verifiable.Verify(manifest);
        if (verification is not BuildResult.Success)
        {
            DiscardFailedBuild(key, index);
            throw ArtifactException.Integrity(
                $"Index {key} failed content verification after build: {verification}");
        }

        // Also check the bytes a caller would store, not only the in-memory object: the open
        // path verifies the FETCHED bytes, so that is the document this build must produce.
        try
        {
            ArtifactVerifier.VerifyManifestBytes(verifiable.SerializeManifest(), manifest.ArtifactId);
        }
        catch (ArtifactException)
        {
            DiscardFailedBuild(key, index);
            throw;
        }

        _manifests[key] = manifest;
    }

    /// <summary>Removes and disposes an index whose build failed verification, so nothing half-built is left behind.</summary>
    /// <param name="key">The registry key of the index.</param>
    /// <param name="index">The index to discard.</param>
    private void DiscardFailedBuild(string key, IVectorIndex index)
    {
        index.Dispose();
        _indexes.TryRemove(key, out _);
    }

    /// <summary>
    /// Drops (removes and disposes) the index for the given table and column.
    /// </summary>
    /// <returns>True if the index was found and removed.</returns>
    public bool DropIndex(string tableName, string columnName)
    {
        var key = MakeKey(tableName, columnName);
        _manifests.TryRemove(key, out _);
        _driftedRowKeys.TryRemove(key, out _);
        _rowKeys.TryRemove(key, out _);
        if (_indexes.TryRemove(key, out var index))
        {
            index.Dispose();
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var (_, index) in _indexes)
        {
            index.Dispose();
        }

        _indexes.Clear();
        _manifests.Clear();
        _rowKeys.Clear();
        _driftedRowKeys.Clear();
    }

    /// <summary>
    /// Gets the DiskANN parameters a build without a declared parameter list uses: the
    /// <see cref="VectorSearchOptions"/> dials, with the dimensionality filled in by the build (issue #960).
    /// </summary>
    internal DiskAnnConfig DiskAnnDefaults => new()
    {
        MaxNeighbors = _options.DefaultDiskAnnMaxNeighbors,
        ConstructionSearchListSize = _options.DefaultDiskAnnConstructionListSize,
        QuerySearchListSize = _options.DefaultDiskAnnQueryListSize,
        Alpha = _options.DefaultDiskAnnAlpha,
        BuildPasses = _options.DefaultDiskAnnBuildPasses,
        TargetRecall = DiskAnnConfig.DefaultTargetRecall,
    };

    private IVectorIndex CreateIndex(
        VectorIndexType indexType,
        int dimensions,
        HnswConfig? config,
        DiskAnnConfig? diskAnn)
    {
        return indexType switch
        {
            VectorIndexType.Flat => new FlatIndex(dimensions),
            VectorIndexType.Hnsw => new HnswIndex(config ?? new HnswConfig
            {
                Dimensions = dimensions,
                M = _options.DefaultM,
                EfConstruction = _options.DefaultEfConstruction,
            }),
            VectorIndexType.DiskAnn => new DiskAnnIndex(ResolveDiskAnnConfig(dimensions, diskAnn)),
            _ => throw new ArgumentOutOfRangeException(nameof(indexType), indexType, "Unsupported vector index type")
        };
    }

    /// <summary>
    /// Completes a DiskANN configuration for one build: the declared (or default) knobs with the dimensionality the
    /// data has, so a parameter never has to name dimensions it cannot know.
    /// </summary>
    /// <param name="dimensions">The dimensionality detected from the table.</param>
    /// <param name="diskAnn">The declared parameters, or <see langword="null"/> for the configured defaults.</param>
    /// <returns>The configuration the graph is built with.</returns>
    private DiskAnnConfig ResolveDiskAnnConfig(int dimensions, DiskAnnConfig? diskAnn)
    {
        var source = diskAnn ?? this.DiskAnnDefaults;
        return new DiskAnnConfig
        {
            Dimensions = dimensions,
            DistanceFunction = source.DistanceFunction,
            MaxNeighbors = source.MaxNeighbors,
            ConstructionSearchListSize = source.ConstructionSearchListSize,
            QuerySearchListSize = source.QuerySearchListSize,
            TargetRecall = source.TargetRecall,
            Alpha = source.Alpha,
            BuildPasses = source.BuildPasses,

            // Issue #966: the quantized traversal is a knob of the graph, so a caller that hands the manager a
            // quantized configuration gets a quantized index — the fields would otherwise be dropped silently.
            Quantization = source.Quantization,
            RescoreDepth = source.RescoreDepth,
        };
    }

    /// <summary>
    /// Detects vector dimensions from the first non-null vector in the result set, and — when the column holds no
    /// vector yet — from the dimension the column was declared with (issue #1056 finding 2).
    /// </summary>
    /// <param name="table">The table the index is built for, asked for the column's declared type.</param>
    /// <param name="rows">The rows the build read, in table order.</param>
    /// <param name="columnName">The VECTOR column.</param>
    /// <returns>The dimensionality the index is built for.</returns>
    /// <remarks>
    /// A build over an empty column used to land on <see cref="DefaultDimensions"/> (1536, the OpenAI embedding size)
    /// even for a column declared <c>VECTOR(3)</c> — the DDL knows the dimension, so the index is now built for the
    /// declared <c>n</c> and the 1536 guess is left for a column declared without one (<c>VECTOR</c>). The error the
    /// guess produced arrived much later, as
    /// <c>Query vector has 3 dimensions, index requires 1536</c> on the first query.
    /// </remarks>
    private static int DetectDimensions(ITable table, List<Dictionary<string, object>> rows, string columnName)
    {
        foreach (var row in rows)
        {
            if (row.TryGetValue(columnName, out var val) && val is not null)
            {
                return CoerceToFloatArray(val).Length;
            }
        }

        int declared = DeclaredDimensions(table, columnName);
        return declared > 0 ? declared : DefaultDimensions;
    }

    /// <summary>
    /// Reads the dimension a column was declared with (<c>VECTOR(3)</c> → 3); 0 when the declaration names none
    /// (<c>VECTOR</c>) or the table keeps no declaration for the column.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="columnName">The column name.</param>
    /// <returns>The declared dimension, or 0.</returns>
    private static int DeclaredDimensions(ITable table, string columnName)
    {
        if (table.GetDeclaredColumnType(columnName) is not { } declared ||
            !declared.TrimStart().StartsWith("VECTOR", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        try
        {
            // The one reader of a VECTOR(n) declaration, so the build and the type provider cannot disagree.
            return VectorTypeProvider.ParseDimensions(declared);
        }
        catch (ArgumentException)
        {
            // A size argument that is not a positive number names no dimension this build can use.
            return 0;
        }
    }

    /// <summary>
    /// Converts various vector representations to float[].
    /// </summary>
    internal static float[] CoerceToFloatArray(object value)
    {
        return value switch
        {
            float[] arr => arr,
            byte[] bytes => VectorSerializer.Deserialize(bytes),
            string json => VectorSerializer.FromJson(json),
            _ => throw new InvalidOperationException(
                $"Cannot convert {value.GetType().Name} to float vector"),
        };
    }

    private string MakeKey(string tableName, string columnName)
        => _scope is null ? $"{tableName}:{columnName}" : $"{_scope}|{tableName}:{columnName}";

    /// <summary>
    /// Serializes the live index for a table and column, so the engine can persist it.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column name.</param>
    /// <returns>
    /// The artifact, or <see langword="null"/> when there is nothing to persist: no index, or an index type with no stored
    /// form (a FLAT index is a linear scan and needs none). HNSW stores its node graph and DISKANN its sealed Vamana graph
    /// (issue #961).
    /// </returns>
    /// <exception cref="Artifacts.ArtifactException">
    /// The index has no stored form that can carry it — a scalar-quantized DISKANN graph (issue #966), whose codes and
    /// calibration the v1 graph component would drop. The caller rebuilds instead of restoring a lie.
    /// </exception>
    public byte[]? TrySerialize(string tableName, string columnName)
    {
        var key = MakeKey(tableName, columnName);
        if (!_indexes.TryGetValue(key, out var index))
        {
            return null;
        }

        byte[]? graph = index switch
        {
            HnswIndex hnsw => HnswPersistence.Serialize(hnsw),
            DiskAnnIndex diskAnn => diskAnn.ToGraphBytes(),
            _ => null,
        };

        if (graph is null)
        {
            return null;
        }

        // Issue #963: once a write has moved the id space, the id → row-key map travels with the graph — the write path
        // hands out ids in the order the rows arrive, so a restore can no longer assume "id = position in the table".
        return _driftedRowKeys.ContainsKey(key) && _rowKeys.TryGetValue(key, out var keys)
            ? VectorIndexPayload.Encode(graph, MapForPersistence(keys))
            : graph;
    }

    /// <summary>
    /// The row-key map as the payload stores it (issue #963): a slot that was removed is written as <see langword="null"/>,
    /// so the restored index keeps the hole in the id space instead of resolving that id to a row.
    /// </summary>
    /// <param name="keys">The live id → row-key map.</param>
    /// <returns>The map to serialise.</returns>
    private static object[] MapForPersistence(object[] keys)
    {
        var payload = new object[keys.LongLength];
        for (int id = 0; id < keys.LongLength; id++)
        {
            payload[id] = ReferenceEquals(keys[id], RemovedRowKey) ? null! : keys[id];
        }

        return payload;
    }

    /// <summary>
    /// The row-key map a restored payload carried, with every slot the payload marked removed put back as the sentinel
    /// (issue #963).
    /// </summary>
    /// <param name="keys">The map the payload carried.</param>
    /// <returns>The map as the manager holds it.</returns>
    private static object[] MapFromPersistence(object[] keys)
    {
        for (int id = 0; id < keys.LongLength; id++)
        {
            keys[id] = keys[id] ?? RemovedRowKey;
        }

        return keys;
    }

    /// <summary>
    /// Restores an artifact a previous <see cref="TrySerialize"/> produced.
    /// </summary>
    /// <param name="table">The table the index belongs to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column name.</param>
    /// <param name="indexType">The declared index type.</param>
    /// <param name="artifact">The bytes from <see cref="TrySerialize"/>.</param>
    /// <returns><see langword="true"/> when the index is live again.</returns>
    /// <remarks>
    /// HNSW and DISKANN have a stored form (a FLAT index is a linear scan and needs none). A corrupt or incompatible
    /// artifact returns <see langword="false"/> and leaves no index behind, so the caller answers with a full scan instead
    /// of trusting a half-read graph.
    /// </remarks>
    public bool LoadSerialized(ITable table, string tableName, string columnName, string indexType, byte[] artifact)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(artifact);

        bool isHnsw = string.Equals(indexType, "HNSW", StringComparison.OrdinalIgnoreCase);
        bool isDiskAnn = string.Equals(indexType, "DISKANN", StringComparison.OrdinalIgnoreCase);
        if ((!isHnsw && !isDiskAnn) || artifact.Length == 0)
        {
            return false;
        }

        var key = MakeKey(tableName, columnName);

        lock (_buildLock)
        {
            try
            {
                if (_indexes.TryRemove(key, out var existing))
                {
                    existing.Dispose();
                }

                // Issue #963: the payload may carry the id → row-key map beside the graph; an older one is the graph alone.
                byte[] payload = VectorIndexPayload.Decode(artifact, out var restoredKeys);

                IVectorIndex restored = isDiskAnn
                    ? DiskAnnIndex.FromGraphBytes(payload)
                    : HnswPersistence.Deserialize(payload);

                if (restoredKeys is not null)
                {
                    // Issue #963: the payload carried the id → row-key map the write path maintained, so the restored
                    // graph resolves every id to the row it actually describes — ids assigned after the build included.
                    _rowKeys[key] = MapFromPersistence(restoredKeys);

                    // Keep the map in the payload: it may already differ from the table's row order, and reading the keys
                    // back out of the table would then resolve the wrong rows.
                    _driftedRowKeys[key] = 0;
                }
                else
                {
                    // An artifact without a map: its ids name the rows the build read, in that order — and the engine
                    // checked the fingerprint against the table before calling here, so those are the rows it holds now.
                    // Read their keys again, or the restored index could not resolve a hit to its row (#962).
                    RememberRowKeys(key, table, table.SelectIncludingRowId(null, null, true, false));
                }

                _indexes[key] = restored;
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or ArtifactException)
            {
                _indexes.TryRemove(key, out _);
                _rowKeys.TryRemove(key, out _);
                return false;
            }
        }
    }
}
