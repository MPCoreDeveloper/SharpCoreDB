// <copyright file="IndexCatalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Interfaces;
using System.Collections.Generic;

/// <summary>
/// The one reader of a table's index catalogue, so every surface answers the same thing.
/// <para>
/// <c>information_schema.indexes</c>, the gRPC <c>GetSchema</c> RPC, the REST <c>/schema</c> endpoint and the ADO.NET
/// schema collection all route through here. It reads the <b>declared definitions</b> — the persisted half of the
/// catalogue — rather than the engine's live registry, which is why the answer is the same on the session that declared
/// the index and on a handle opened after a restart.
/// </para>
/// </summary>
public static class IndexCatalog
{
    /// <summary>
    /// Describes a table's indexes: the key first (when it has one), then every declared index, one entry per indexed
    /// column.
    /// </summary>
    /// <param name="table">The table to describe; <see langword="null"/> yields an empty list.</param>
    /// <returns>Index name, indexed column, index type (the vector algorithm for a vector index) and uniqueness.</returns>
    public static IReadOnlyList<(string IndexName, string ColumnName, string IndexType, bool IsUnique)> Describe(ITable? table)
    {
        var described = DescribeWithKey(table);
        var snapshot = new List<(string IndexName, string ColumnName, string IndexType, bool IsUnique)>(described.Count);
        foreach (var index in described)
        {
            snapshot.Add((index.IndexName, index.ColumnName, index.IndexType, index.IsUnique));
        }

        return snapshot;
    }

    /// <summary>
    /// Describes a table's indexes as <see cref="Describe"/> does, marking the rows of the key's index.
    /// </summary>
    /// <param name="table">The table to describe; <see langword="null"/> yields an empty list.</param>
    /// <returns>Index name, indexed column, index type, uniqueness and whether the row belongs to the key's index.</returns>
    internal static List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)> DescribeWithKey(ITable? table)
    {
        if (table is null)
        {
            return [];
        }

        var snapshot = new List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)>();
        var columns = table.Columns;
        AddPrimaryKeyRows(snapshot, table, columns);
        AddRegisteredIndexRows(snapshot, table);
        return snapshot;
    }

    /// <summary>
    /// One entry per catalogue index name — the index's leading row — in catalogue order: the key's index first, then
    /// the declared definitions. The usage view, <c>PRAGMA index_usage</c> and the per-column attribution map all read
    /// this list (issue #933), so they agree on an index's name, its leading key column and its kind.
    /// </summary>
    /// <param name="table">The table to describe; <see langword="null"/> yields an empty list.</param>
    /// <returns>Index name, leading key column, index type and whether the row belongs to the key's own index.</returns>
    internal static List<(string IndexName, string ColumnName, string IndexType, bool IsPrimaryKey)> DistinctIndexes(ITable? table)
    {
        var indexes = new List<(string IndexName, string ColumnName, string IndexType, bool IsPrimaryKey)>();
        foreach (var (indexName, columnName, indexType, _, isPrimaryKey) in DistinctDefinitions(table))
        {
            indexes.Add((indexName, columnName, indexType, isPrimaryKey));
        }

        return indexes;
    }

    /// <summary>
    /// One entry per catalogue index name, keeping its uniqueness: the row set of <c>sys.indexes</c> under the T-SQL
    /// profile (issue #937) — the key's index first, then the declared definitions. The T-SQL view reports these rows
    /// in SQL Server's vocabulary, so it reads its rows from here and cannot disagree with
    /// <c>information_schema.indexes</c> about which indexes exist, over which columns or whether they are unique.
    /// </summary>
    /// <param name="table">The table to describe; <see langword="null"/> yields an empty list.</param>
    /// <returns>Index name, leading key column, index type, uniqueness and whether the row belongs to the key's index.</returns>
    internal static List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)> DistinctDefinitions(ITable? table)
    {
        var indexes = new List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (indexName, columnName, indexType, isUnique, isPrimaryKey) in DescribeWithKey(table))
        {
            if (string.IsNullOrWhiteSpace(indexName) || !seen.Add(indexName))
            {
                continue;
            }

            indexes.Add((indexName, columnName, indexType, isUnique, isPrimaryKey));
        }

        return indexes;
    }

    /// <summary>Reports the primary key's index rows: the composite key's one index, or the single key column's.</summary>
    /// <param name="snapshot">The rows collected so far.</param>
    /// <param name="table">The table.</param>
    /// <param name="columns">The table's columns.</param>
    private static void AddPrimaryKeyRows(
        List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)> snapshot,
        ITable table,
        List<string> columns)
    {
        // The key is an index the engine always maintains and the schema always persists, so it is reported under the
        // key column's name — a row a reopened handle can reproduce. A composite key is one index over every key column,
        // named as PostgreSQL names a key's index (`<table>_pkey`): single-file storage keeps its last column
        // as the storage key and directory storage the hidden row id, and neither is the key a client declared. The
        // automatic per-column hash indexes are not reported: they are created at CREATE TABLE time, never restored, and
        // reporting them made the same table describe itself differently on every open.
        var keyOrdinals = MetadataProjection.KeyOrdinals(table, out bool declared);
        if (declared && keyOrdinals.Count > 1)
        {
            var name = QualifiedName.Split(table.Name).LocalName + "_pkey";
            foreach (var ordinal in keyOrdinals)
            {
                if (ordinal >= 0 && ordinal < columns.Count)
                {
                    snapshot.Add((name, columns[ordinal], "BTREE", true, true));
                }
            }

            return;
        }

        if (table.PrimaryKeyIndex >= 0 && table.PrimaryKeyIndex < columns.Count)
        {
            var keyColumn = columns[table.PrimaryKeyIndex];
            snapshot.Add((keyColumn, keyColumn, "BTREE", true, true));
        }
    }

    /// <summary>Reports one row per column for every registered index definition.</summary>
    /// <param name="snapshot">The rows collected so far.</param>
    /// <param name="table">The table.</param>
    private static void AddRegisteredIndexRows(
        List<(string IndexName, string ColumnName, string IndexType, bool IsUnique, bool IsPrimaryKey)> snapshot,
        ITable table)
    {
        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (string.IsNullOrWhiteSpace(definition.Name) || definition.Columns is not { Count: > 0 } indexed)
            {
                continue;
            }

            var indexType = definition.Kind == PersistedIndexDto.VectorKind
                ? definition.Algorithm ?? "FLAT"
                : definition.Kind ?? PersistedIndexDto.HashKind;

            foreach (var column in indexed)
            {
                snapshot.Add((definition.Name, column, indexType, definition.IsUnique, false));
            }
        }
    }
}
