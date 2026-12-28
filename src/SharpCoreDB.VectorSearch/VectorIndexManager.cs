// <copyright file="VectorIndexManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch;

using System.Collections.Concurrent;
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
            id >= keys.LongLength)
        {
            return false;
        }

        rowKey = keys[id];
        return true;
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

        var wanted = new HashSet<object>(rowKeys);
        for (int id = 0; id < keys.LongLength; id++)
        {
            if (wanted.Contains(keys[id]))
            {
                ids.Add(id);
            }
        }

        return true;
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
    public byte[]? TrySerialize(string tableName, string columnName)
    {
        var key = MakeKey(tableName, columnName);
        if (!_indexes.TryGetValue(key, out var index))
        {
            return null;
        }

        return index switch
        {
            HnswIndex hnsw => HnswPersistence.Serialize(hnsw),
            DiskAnnIndex diskAnn => diskAnn.ToGraphBytes(),
            _ => null,
        };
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

                IVectorIndex restored = isDiskAnn
                    ? DiskAnnIndex.FromGraphBytes(artifact)
                    : HnswPersistence.Deserialize(artifact);

                // The ids in the artifact name the rows the build read, in that order — and the engine checked the
                // fingerprint against the table before calling here, so those are the rows it holds now. Read their
                // keys again, or the restored index could not resolve a hit to its row (#962).
                RememberRowKeys(key, table, table.SelectIncludingRowId(null, null, true, false));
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
