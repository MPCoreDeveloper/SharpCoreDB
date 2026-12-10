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
        if (table is null)
        {
            return [];
        }

        var snapshot = new List<(string IndexName, string ColumnName, string IndexType, bool IsUnique)>();

        // The key is an index the engine always maintains and the schema always persists, so it is reported under the
        // key column's name — a row a reopened handle can reproduce. The automatic per-column hash indexes are not
        // reported: they are created at CREATE TABLE time, never restored, and reporting them made the same table
        // describe itself differently on every open.
        if (table.PrimaryKeyIndex >= 0 && table.PrimaryKeyIndex < table.Columns.Count)
        {
            var keyColumn = table.Columns[table.PrimaryKeyIndex];
            snapshot.Add((keyColumn, keyColumn, "BTREE", true));
        }

        foreach (var definition in table.RegisteredIndexDefinitions)
        {
            if (string.IsNullOrWhiteSpace(definition.Name) || definition.Columns is not { Count: > 0 } columns)
            {
                continue;
            }

            var indexType = definition.Kind == PersistedIndexDto.VectorKind
                ? definition.Algorithm ?? "FLAT"
                : definition.Kind ?? PersistedIndexDto.HashKind;

            foreach (var column in columns)
            {
                snapshot.Add((definition.Name, column, indexType, definition.IsUnique));
            }
        }

        return snapshot;
    }
}
