// <copyright file="VectorQueryOptimizer.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch;

using System.Collections.Frozen;
using SharpCoreDB.Constants;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Implements <see cref="IVectorQueryOptimizer"/> by routing eligible queries
/// to live <see cref="IVectorIndex"/> instances managed by <see cref="VectorIndexManager"/>.
/// <para>
/// Detects the pattern: <c>ORDER BY vec_distance_*(col, query) LIMIT k</c>
/// and replaces full table scan + sort with an index-accelerated top-k search.
/// </para>
/// </summary>
public sealed class VectorQueryOptimizer(VectorIndexManager indexManager) : IVectorQueryOptimizer
{
    private static readonly FrozenSet<string> DistanceFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "VEC_DISTANCE_COSINE",
        "VEC_DISTANCE_L2",
        "VEC_DISTANCE_DOT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly VectorIndexManager _indexManager = indexManager ?? throw new ArgumentNullException(nameof(indexManager));

    /// <inheritdoc />
    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit)
    {
        if (limit <= 0)
            return false;

        if (!DistanceFunctions.Contains(distanceFunctionName))
            return false;

        return _indexManager.HasIndex(tableName, columnName);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt)
    {
        ArgumentNullException.ThrowIfNull(table);

        var index = _indexManager.GetIndex(tableName, vectorColumnName)
            ?? throw new InvalidOperationException(
                $"No vector index found for {tableName}.{vectorColumnName}. Run CREATE VECTOR INDEX first.");

        // Coerce query vector to float[]
        float[] query = queryVector switch
        {
            float[] arr => arr,
            byte[] bytes => VectorSerializer.Deserialize(bytes),
            string json => VectorSerializer.FromJson(json),
            null => throw new ArgumentException("Query vector cannot be null"),
            _ => throw new ArgumentException($"Unsupported query vector type: {queryVector.GetType().Name}"),
        };

        // Execute index search — returns pre-sorted top-k by distance
        if (index.Count == 0)
        {
            // An index that knows no vector cannot answer a top-k (issue #1056 finding 2): `CREATE VECTOR INDEX` on a
            // still-empty VECTOR(n) column followed by the INSERTs leaves a graph that has seen none of the rows, and
            // searching it would answer with nothing instead of the k nearest — fewer rows than the query asked for,
            // silently. The caller scans instead, exactly as for a hit that no longer resolves (issue #962).
            return null;
        }

        var searchResults = index.Search(query, limit);

        // Resolve the k hits by row key (issue #962): an id is the row's position when the index was built, and the key
        // recorded at build time turns a hit into that row — k point lookups instead of materialising the whole table.
        var results = new List<Dictionary<string, object>>(searchResults.Count);
        foreach (var sr in searchResults)
        {
            if (!_indexManager.TryGetRowKey(tableName, vectorColumnName, sr.Id, out var rowKey))
            {
                // No map (a keyless table, or an index built elsewhere): the caller scans rather than guesses.
                return null;
            }

            var row = table.FindByPrimaryKey(rowKey);
            if (row is null)
            {
                // The row is gone (deleted since the build, or the index is stale): an answer that silently drops it
                // would be shorter than k, so the caller scans.
                return null;
            }

            var copy = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
            StripHiddenColumns(copy);
            copy["distance"] = sr.Distance;
            results.Add(copy);
        }

        return results;
    }

    /// <summary>
    /// Removes the hidden storage columns (<c>_rowid</c>, <c>__scdb_vrowid</c>) from a row read by key: a scan strips
    /// them, so an optimized row must not carry them either — <c>SELECT *</c> would otherwise show a different column
    /// set with an index than without one (issue #962).
    /// </summary>
    /// <param name="row">The row to clean.</param>
    private static void StripHiddenColumns(Dictionary<string, object> row)
    {
        if (row.Count == 0)
        {
            return;
        }

        foreach (var column in row.Keys.Where(PersistenceConstants.IsHiddenInternalColumnName).ToList())
        {
            row.Remove(column);
        }
    }

    /// <inheritdoc />
    public string GetExplainPlan(string tableName, string columnName)
    {
        var index = _indexManager.GetIndex(tableName, columnName);
        if (index is null)
            return "Vector Full Scan (no index)";

        return index.IndexType switch
        {
            VectorIndexType.Hnsw => $"Vector Index Scan (HNSW, count={index.Count})",
            VectorIndexType.Flat => $"Vector Index Scan (Flat/Exact, count={index.Count})",
            // The graph's own knobs and the engine that answers with them (issue #960): R, L_build and L_search are
            // what a query plan reader needs to tell two DISKANN indexes apart.
            VectorIndexType.DiskAnn when index is DiskAnnIndex graph =>
                $"Vector Index Scan (DiskAnn, count={index.Count}, R={graph.Config.MaxNeighbors}, " +
                $"L_build={graph.Config.ConstructionSearchListSize}, L_search={graph.Config.QuerySearchListSize}, " +
                $"{DiskAnnIndex.EngineId}@{DiskAnnIndex.EngineRevision})",
            _ => $"Vector Index Scan ({index.IndexType})",
        };
    }

    /// <inheritdoc />
    public void BuildIndex(ITable table, string tableName, string columnName, string indexType) =>
        this.BuildIndex(table, tableName, columnName, indexType, parameters: null);

    /// <inheritdoc />
    public void BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        string indexType,
        IReadOnlyDictionary<string, string>? parameters)
    {
        // The SQL parser whitelists FLAT / HNSW / DISKANN (see SqlParser.DDL.cs). DISKANN used to
        // fall into the default arm and silently build a FlatIndex, so `USING DISKANN` produced an
        // exact scan behind a DiskANN-shaped name.
        var type = indexType.ToUpperInvariant() switch
        {
            "HNSW" => VectorIndexType.Hnsw,
            "DISKANN" => VectorIndexType.DiskAnn,
            "FLAT" => VectorIndexType.Flat,
            _ => VectorIndexType.Flat,
        };

        // The graph parameters the statement named (issue #960). Absent knobs take the VectorSearchOptions defaults,
        // which the manager owns — so a bare `USING DISKANN` builds from the same table of defaults as before.
        var diskAnn = type == VectorIndexType.DiskAnn ? CreateDiskAnnConfig(parameters) : null;

        _indexManager.BuildIndex(table, tableName, columnName, type, config: null, diskAnn: diskAnn);
    }

    /// <summary>
    /// Turns a declared parameter map into the graph configuration for one build, starting from the manager's
    /// configured defaults and overriding only the knobs the statement named.
    /// </summary>
    /// <param name="parameters">The canonical map, or <see langword="null"/> when the statement named none.</param>
    /// <returns>The configuration, or <see langword="null"/> when there is nothing to override.</returns>
    private DiskAnnConfig? CreateDiskAnnConfig(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return null;
        }

        DiskAnnConfig defaults = _indexManager.DiskAnnDefaults;
        return new DiskAnnConfig
        {
            MaxNeighbors = DiskAnnParameters.ReadInt(
                parameters, DiskAnnParameters.MaxNeighbors, defaults.MaxNeighbors),
            ConstructionSearchListSize = DiskAnnParameters.ReadInt(
                parameters, DiskAnnParameters.ConstructionListSize, defaults.ConstructionSearchListSize),
            QuerySearchListSize = DiskAnnParameters.ReadInt(
                parameters, DiskAnnParameters.QueryListSize, defaults.QuerySearchListSize),
            Alpha = DiskAnnParameters.ReadDouble(parameters, DiskAnnParameters.Alpha, defaults.Alpha),
            BuildPasses = DiskAnnParameters.ReadInt(
                parameters, DiskAnnParameters.BuildPasses, defaults.BuildPasses),
            TargetRecall = DiskAnnParameters.ReadDouble(
                parameters, DiskAnnParameters.TargetRecall, defaults.TargetRecall),
            DistanceFunction = defaults.DistanceFunction,
        };
    }

    /// <inheritdoc />
    public void DropIndex(string tableName, string columnName)
    {
        _indexManager.DropIndex(tableName, columnName);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A scoped optimizer keys its indexes per database, so two databases that declare an index on the same table and column
    /// do not share one registry entry (the manager is a DI singleton).
    /// </remarks>
    public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
        new VectorQueryOptimizer(_indexManager.CreateScoped(databaseScope));

    /// <inheritdoc />
    public byte[]? TrySerializeIndex(string tableName, string columnName) =>
        _indexManager.TrySerialize(tableName, columnName);

    /// <inheritdoc />
    /// <remarks>
    /// The identity an artifact is stamped with and compared against (issue #961): the engine that actually builds the
    /// graph for the declared index kind, with the revision whose behaviour formed it. An index kind this optimizer does
    /// not know answers <see langword="null"/>, and the artifact then falls back to the type + fingerprint rule.
    /// </remarks>
    public VectorIndexIdentity? DescribeEngine(string indexType) => indexType?.Trim().ToUpperInvariant() switch
    {
        "DISKANN" => new VectorIndexIdentity(DiskAnnIndex.EngineId, DiskAnnIndex.EngineRevision),
        "HNSW" => new VectorIndexIdentity(HnswIndex.EngineId, HnswIndex.EngineRevision),
        "FLAT" => new VectorIndexIdentity(FlatIndex.EngineId, FlatIndex.EngineRevision),
        _ => null,
    };

    /// <inheritdoc />
    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact) =>
        _indexManager.LoadSerialized(table, tableName, columnName, indexType, artifact);
}
