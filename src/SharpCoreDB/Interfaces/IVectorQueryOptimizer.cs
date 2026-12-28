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

    /// <summary>
    /// Reports a row that was just written — inserted, or updated to a new image — to the live vector index, so an
    /// optimised query keeps answering the table as it is now instead of the table as it was at build time (issue #963).
    /// </summary>
    /// <param name="table">The table the row belongs to.</param>
    /// <param name="tableName">The table name (for index registry lookup).</param>
    /// <param name="rowKey">
    /// The row's key — the primary-key value, or the hidden row id — or <see langword="null"/> when the table has no key
    /// to name the row by (in which case an implementation that cannot address the row must not guess one).
    /// </param>
    /// <param name="vectorOrNull">
    /// The row's value for one of the vector-indexed columns, or <see langword="null"/> when the row holds none — the
    /// vector the index should now hold for that row. A table declares one call per vector-indexed column.
    /// </param>
    /// <remarks>
    /// <para>
    /// Called <b>after</b> the row is durable (from <c>Table.Insert</c> / <c>Update</c> / <c>Delete</c> and their batch
    /// forms), and it is <b>best-effort by design</b>: a failure never fails the write, and an implementation that cannot
    /// apply the change must <b>drop</b> its live index so the next query scans. A graph that has fallen behind the table
    /// answers a question nobody asked, which is worse than the scan it replaces.
    /// </para>
    /// <para>
    /// A default interface member, so an optimizer written before issue #963 keeps compiling: the default does nothing,
    /// which is exactly what it did before — and such an optimizer's live index goes stale silently, so a host that wants
    /// writes to keep up installs one that implements this member.
    /// </para>
    /// </remarks>
    void OnRowChanged(ITable table, string tableName, object? rowKey, object? vectorOrNull)
    {
    }

    /// <summary>
    /// Reports a row that was just deleted to the live vector index, so the index stops answering with it (issue #963).
    /// </summary>
    /// <param name="table">The table the row belonged to.</param>
    /// <param name="tableName">The table name (for index registry lookup).</param>
    /// <param name="rowKey">The key of the deleted row, or <see langword="null"/> when the table names no row by key.</param>
    /// <remarks>
    /// The companion of <see cref="OnRowChanged"/>: same call site (after the row is durable), same best-effort rule, and
    /// the same answer to anything it cannot apply — drop the live index rather than keep answering from it.
    /// </remarks>
    void OnRowRemoved(ITable table, string tableName, object? rowKey)
    {
    }

    /// <summary>
    /// Reports whether the live index for a table and column still describes exactly the rows the table holds now, so a
    /// close can persist a graph that writes have kept up to date (issue #963).
    /// </summary>
    /// <param name="table">The table the index belongs to.</param>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The vector column.</param>
    /// <returns>
    /// <see langword="true"/> when the index was maintained by <see cref="OnRowChanged"/>/<see cref="OnRowRemoved"/> and
    /// still holds the table's rows; <see langword="false"/> when it is absent, or when this implementation cannot tell.
    /// </returns>
    /// <remarks>
    /// The engine persists a graph only when the fingerprint recorded at build time still matches the table, or when this
    /// member says the graph has been kept in step since — so a write the index never heard about keeps its artifact from
    /// being written. The default is <see langword="false"/> ("I cannot tell"), which leaves the fingerprint rule alone.
    /// </remarks>
    bool IsIndexInStep(ITable table, string tableName, string columnName) => false;
}
