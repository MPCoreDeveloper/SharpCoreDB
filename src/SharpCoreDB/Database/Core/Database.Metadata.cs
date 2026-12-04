// <copyright file="Database.Metadata.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: Moved from root to Database/Core/
// Original: SharpCoreDB/Database.Metadata.cs
// New: SharpCoreDB/Database/Core/Database.Metadata.cs
// Date: December 2025

namespace SharpCoreDB;

using SharpCoreDB.Interfaces;

/// <summary>
/// Database metadata implementation for schema discovery (IMetadataProvider).
/// 
/// Location: Database/Core/Database.Metadata.cs
/// Purpose: Implements IMetadataProvider for table/column metadata discovery
/// Used by: ADO.NET provider, Entity Framework provider, schema tools
/// </summary>
public partial class Database : IMetadataProvider
{
    /// <inheritdoc />
    public bool TryGetTable(string tableName, out ITable table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        return tables.TryGetValue(tableName, out table);
    }

    /// <inheritdoc />
    public IReadOnlyList<TableInfo> GetTables()
    {
        if (tables is null || tables.Count == 0)
        {
            return [];  // ✅ C# 15: collection expression
        }

        List<TableInfo> list = new(tables.Count);  // ✅ C# 15: target-typed new
        foreach (var kvp in tables)
        {
            list.Add(MetadataProjection.DescribeTable(kvp.Key, kvp.Value));
        }
        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<ColumnInfo> GetColumns(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            return [];  // ✅ C# 15: collection expression
        }

        return MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
    }

    /// <summary>
    /// Gets column metadata including hidden columns (e.g., internal <c>_rowid</c>).
    /// Unlike <see cref="GetColumns"/>, this returns ALL columns, marking hidden ones
    /// with <see cref="ColumnInfo.IsHidden"/> = <c>true</c>.
    /// </summary>
    /// <param name="tableName">The table name to retrieve column info for.</param>
    /// <returns>All columns including hidden internal columns.</returns>
    public IReadOnlyList<ColumnInfo> GetColumnsIncludingHidden(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            return [];
        }

        return MetadataProjection.DescribeColumns(tableName, table, includeHidden: true);
    }

    /// <summary>
    /// Gets the collation type for a specific column in a table.
    /// ✅ COLLATE Phase 3: Helper method for query execution collation resolution.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="columnName">The column name.</param>
    /// <returns>The collation type for the column, or Binary if not found.</returns>
    public CollationType GetColumnCollation(string tableName, string columnName)
    {
        if (!tables.TryGetValue(tableName, out var table))
            return CollationType.Binary;

        var columnIndex = table.Columns.IndexOf(columnName);
        if (columnIndex < 0 || columnIndex >= table.ColumnCollations.Count)
            return CollationType.Binary;

        return table.ColumnCollations[columnIndex];
    }
}
