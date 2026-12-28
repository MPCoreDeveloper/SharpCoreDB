// <copyright file="IVectorQueryOptimizer.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

/// <summary>
/// Optional extension point for vector query optimization.
/// When registered, the query planner detects <c>ORDER BY vec_distance_*(col, query) LIMIT k</c>
/// patterns and routes them to a vector index (HNSW/Flat) instead of performing a full table scan.
/// Zero overhead when not registered — all call sites are guarded by null checks.
/// </summary>
public interface IVectorQueryOptimizer
{
    /// <summary>
    /// Checks whether a vector index exists for the given table and column,
    /// and the specified distance function is supported.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <param name="distanceFunctionName">The uppercase function name (e.g., "VEC_DISTANCE_COSINE").</param>
    /// <param name="limit">The LIMIT value from the query.</param>
    /// <returns>True if this query can be optimized via a vector index.</returns>
    bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit);

    /// <summary>
    /// Executes an optimized vector search using the appropriate index.
    /// Returns pre-sorted top-k row IDs + distances, skipping the full table scan and sort.
    /// </summary>
    /// <param name="table">The table to search.</param>
    /// <param name="tableName">The table name (for index registry lookup).</param>
    /// <param name="vectorColumnName">The VECTOR column name used in the distance function.</param>
    /// <param name="distanceFunctionName">The uppercase function name.</param>
    /// <param name="queryVector">The query vector (float[], byte[], or JSON string).</param>
    /// <param name="limit">Maximum number of results (k).</param>
    /// <param name="noEncrypt">Whether to bypass encryption.</param>
    /// <returns>
    /// Pre-sorted results with a "distance" key included, ordered closest first — all <paramref name="limit"/> of them,
    /// or <see langword="null"/> when the optimizer cannot answer the query exactly (issue #962: a hit that cannot be
    /// resolved to its row, or an index without a recorded row-key map; issue #1056: an index built over an empty
    /// column, which holds no vector and therefore knows none of the rows). The caller then scans: a shorter answer, or
    /// one guessed from a position, is never an acceptable substitute.
    /// </returns>
    List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt);

    /// <summary>
    /// Executes an optimized vector search restricted to a key set (issue #965) — the filtered form of
    /// <see cref="ExecuteOptimized(ITable, string, string, string, object?, int, bool)"/>.
    /// </summary>
    /// <param name="table">The table to search.</param>
    /// <param name="tableName">The table name (for index registry lookup).</param>
    /// <param name="vectorColumnName">The VECTOR column name used in the distance function.</param>
    /// <param name="distanceFunctionName">The uppercase function name.</param>
    /// <param name="queryVector">The query vector (float[], byte[], or JSON string).</param>
    /// <param name="limit">Maximum number of results (k).</param>
    /// <param name="noEncrypt">Whether to bypass encryption.</param>
    /// <param name="filter">The key set the <c>WHERE</c> clause reduced to.</param>
    /// <returns>
    /// Pre-sorted results carrying a <c>"distance"</c> key, all of them rows of the key set — fewer than
    /// <paramref name="limit"/> when the key set holds fewer rows, and empty when it holds none. <see langword="null"/>
    /// when the optimizer cannot answer the filtered query exactly, in which case the caller scans exactly as it did
    /// before the filter route existed.
    /// </returns>
    /// <remarks>
    /// A default interface member, so an optimizer written before issue #965 keeps compiling: <see langword="null"/>
    /// is "I cannot answer a filtered query", which is the scan. It must never answer with the unfiltered top-k —
    /// that would return rows the <c>WHERE</c> clause excluded.
    /// </remarks>
    List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt,
        VectorKeySetFilter filter) => null;

    /// <summary>
    /// Returns a human-readable explain plan description for EXPLAIN queries.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <returns>Description like "Vector Index Scan (HNSW, ef=50)" or "Vector Full Scan (Exact)".</returns>
    string GetExplainPlan(string tableName, string columnName);

    /// <summary>
    /// Returns the explain plan of a filtered vector query (issue #965): the plan of
    /// <see cref="GetExplainPlan(string, string)"/> plus the filter and the beam the query would run with.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <param name="filter">The key set the <c>WHERE</c> reduced to, or <see langword="null"/> for no filter.</param>
    /// <returns>The plan description, naming the filter and the beam.</returns>
    /// <remarks>
    /// Additive default member: an optimizer that predates issue #965 describes the unfiltered plan, which is
    /// accurate for it — such an optimizer scans a filtered query.
    /// </remarks>
    string GetExplainPlan(string tableName, string columnName, VectorKeySetFilter? filter) =>
        filter is null
            ? GetExplainPlan(tableName, columnName)
            : $"{GetExplainPlan(tableName, columnName)}, filter={filter.ColumnName} (scanned)";

    /// <summary>
    /// Builds or rebuilds a vector index from the current table data.
    /// Called when CREATE VECTOR INDEX is executed.
    /// </summary>
    /// <param name="table">The table containing vector data.</param>
    /// <param name="tableName">The table name for registry keying.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <param name="indexType">The index type ("FLAT" or "HNSW").</param>
    void BuildIndex(ITable table, string tableName, string columnName, string indexType);

    /// <summary>
    /// Builds or rebuilds a vector index with the graph parameters the declaring statement named — the
    /// <c>USING DISKANN ( max_neighbors = 64, … )</c> list (issue #960) — instead of the implementation's own defaults.
    /// </summary>
    /// <param name="table">The table containing vector data.</param>
    /// <param name="tableName">The table name for registry keying.</param>
    /// <param name="columnName">The VECTOR column name.</param>
    /// <param name="indexType">The index type ("FLAT", "HNSW" or "DISKANN").</param>
    /// <param name="parameters">
    /// The canonical parameter map the definition carries (<c>SharpCoreDB.Services.DiskAnnParameters</c>), or
    /// <see langword="null"/> when the statement named none.
    /// </param>
    /// <remarks>
    /// A default interface member, so an optimizer written before the parameter channel keeps compiling: it delegates
    /// to <see cref="BuildIndex(ITable, string, string, string)"/> and simply ignores the parameters — its index is
    /// built with its own defaults, which is exactly what it did before. <c>USING DISKANN(knob = value)</c> is still
    /// honoured by the engine's definition, so nothing is silently lost from the catalogue when such an optimizer is
    /// installed.
    /// </remarks>
    void BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        string indexType,
        IReadOnlyDictionary<string, string>? parameters)
        => BuildIndex(table, tableName, columnName, indexType);

    /// <summary>
    /// Drops a vector index from the registry.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The column name.</param>
    void DropIndex(string tableName, string columnName);

    /// <summary>
    /// Returns an optimizer bound to one database, so two databases that declare an index on the same table and column do
    /// not share one registry entry.
    /// </summary>
    /// <param name="databaseScope">A stable identity for the database (its path).</param>
    /// <returns>A scoped optimizer — <see langword="this"/> when the implementation keeps no per-database state.</returns>
    IVectorQueryOptimizer CreateScoped(string databaseScope) => this;

    /// <summary>
    /// Serializes the built index for a table and column, so the engine can persist it and restore the acceleration on the
    /// next open instead of rebuilding from the rows.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The column name.</param>
    /// <returns>The artifact bytes, or <see langword="null"/> when this implementation has nothing to persist.</returns>
    byte[]? TrySerializeIndex(string tableName, string columnName) => null;

    /// <summary>
    /// Describes the vector engine that answers for a declared index kind, so the engine can record the identity in an
    /// artifact and refuse an artifact another engine (or another engine revision) wrote (issue #961).
    /// </summary>
    /// <param name="indexType">The declared index type ("FLAT", "HNSW" or "DISKANN").</param>
    /// <returns>
    /// The engine identity, or <see langword="null"/> when this implementation does not describe its engines — an
    /// optimizer that predates the identity keeps the older rule, where the declared index type and the vector
    /// fingerprint alone decide whether an artifact is restored.
    /// </returns>
    VectorIndexIdentity? DescribeEngine(string indexType) => null;

    /// <summary>
    /// Restores a persisted index artifact.
    /// </summary>
    /// <param name="table">The table the index belongs to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The column name.</param>
    /// <param name="indexType">The declared index type (<c>FLAT</c> or <c>HNSW</c>).</param>
    /// <param name="artifact">The bytes a previous <see cref="TrySerializeIndex"/> produced.</param>
    /// <remarks>
    /// The default does nothing, and the engine then answers with a full scan — correct, just not accelerated. The artifact
    /// is opaque to the engine: only the implementation that wrote it knows its format.
    /// </remarks>
    void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact)
    {
    }
}
