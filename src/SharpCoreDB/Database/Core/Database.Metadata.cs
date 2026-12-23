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
        List<TableInfo> list = new(tables.Count);

        if (tables is not null)
        {
            // ✅ C# 15: collection expression
            foreach (var kvp in tables)
            {
                list.Add(MetadataProjection.DescribeTable(kvp.Key, kvp.Value));  // ✅ C# 15: target-typed new
            }
        }

        // Issue #570: a view is a catalog object too, so it is listed here with its type and its columns are
        // answered by GetColumns — that is how the gRPC GetSchema RPC and REST /schema start seeing views.
        foreach (var view in GetViews())
        {
            list.Add(new TableInfo { Name = view.Name, Type = "VIEW" });
        }

        return list;
    }

    /// <inheritdoc />
    public IReadOnlyList<ColumnInfo> GetColumns(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            return ColumnsOfView(tableName);
        }

        return MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
    }

    /// <inheritdoc />
    public IReadOnlyList<IndexDescriptor> GetIndexes(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            // A view has no index of its own; the columns it derives from belong to the base table.
            return [];
        }

        // The key is reported with IsPrimaryKey set: IndexCatalog already puts it first under its column's name, and a tool
        // needs to tell the key apart from a UNIQUE index on the same column.
        var primaryKeyColumn = table.PrimaryKeyIndex >= 0 && table.PrimaryKeyIndex < table.Columns.Count
            ? table.Columns[table.PrimaryKeyIndex]
            : null;

        return IndexCatalog.Describe(table)
            .Select(index => new IndexDescriptor
            {
                Table = tableName,
                Name = index.IndexName,
                Column = index.ColumnName,
                Kind = index.IndexType,
                IsUnique = index.IsUnique,
                IsPrimaryKey = string.Equals(index.IndexName, primaryKeyColumn, StringComparison.Ordinal) &&
                               string.Equals(index.ColumnName, primaryKeyColumn, StringComparison.Ordinal),
            })
            .ToList();
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetSchemas() => GetSharedSqlParser().GetSchemaNames();

    /// <inheritdoc />
    public IReadOnlyList<ViewInfo> GetViews()
    {
        List<ViewInfo> views = [];
        foreach (var definition in GetSharedSqlParser().GetRegisteredViews())
        {
            views.Add(new ViewInfo
            {
                Name = definition.Name,
                Definition = definition.SelectQuery,
                IsMaterialized = definition.IsMaterialized,
                Columns = SharpCoreDB.Services.SqlViewColumns.Describe(
                    definition.Name,
                    definition.SelectQuery,
                    ResolveBaseColumns,
                    definition.Columns),
            });
        }

        return views;
    }

    private IReadOnlyList<ColumnInfo> ColumnsOfView(string tableName)
    {
        foreach (var view in GetViews())
        {
            if (view.Name.Equals(tableName, StringComparison.OrdinalIgnoreCase))
            {
                return view.Columns;
            }
        }

        return [];
    }

    /// <summary>
    /// Gets the stored procedures of this database (issue #658) — the same registry the catalogue persists, so a
    /// reopened database reports them and no consumer has to parse DDL to list or describe one.
    /// </summary>
    /// <returns>One record per procedure, ordered by name; empty when the database declares none.</returns>
    public IReadOnlyList<ProcedureInfo> GetProcedures() =>
        MetadataProjection.DescribeProcedures(GetSharedSqlParser().GetRegisteredProcedures());

    /// <summary>
    /// Gets the sequences of this database (issue #874) — the registry the catalogue persists, so a reopened database
    /// reports them with their current values.
    /// </summary>
    /// <returns>One record per sequence, ordered by name; empty when the database declares none.</returns>
    public IReadOnlyList<SequenceInfo> GetSequences() =>
        MetadataProjection.DescribeSequences(GetSharedSqlParser().GetRegisteredSequences());

    private IReadOnlyList<ColumnInfo> ResolveBaseColumns(string tableName) =>
        tables.TryGetValue(tableName, out var baseTable)
            ? MetadataProjection.DescribeColumns(tableName, baseTable, includeHidden: false)
            : [];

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
    /// Gets a table's constraints from the engine's own model — the primary key, the unique constraints, per-column
    /// NOT NULL, the table- and column-level CHECK expressions, and the foreign keys with their referenced
    /// table/column and referential actions (issue #574).
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>One record per constraint, or an empty list when the table does not exist.</returns>
    public IReadOnlyList<ConstraintDescriptor> GetConstraints(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            return [];
        }

        var info = MetadataProjection.DescribeTable(tableName, table);
        var columns = MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
        return TableConstraints.Read(info, columns, table, GetTables(), LookupTable);
    }

    /// <summary>Resolves a live table by name, so a foreign key reports the declared name of the key it references.</summary>
    /// <param name="name">The table name.</param>
    /// <returns>The table, or <see langword="null"/>.</returns>
    private ITable? LookupTable(string name) => tables.TryGetValue(name, out var found) ? found : null;

    /// <summary>
    /// Gets a <c>CREATE TABLE</c> statement that recreates the table from metadata (issue #574), so a schema tool can
    /// script or compare a table without silently dropping its primary key, uniques, foreign keys, checks or defaults.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The statement, or <c>null</c> when the table does not exist.</returns>
    public string? GetCreateTableScript(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!tables.TryGetValue(tableName, out var table))
        {
            return null;
        }

        var info = MetadataProjection.DescribeTable(tableName, table);
        var columns = MetadataProjection.DescribeColumns(tableName, table, includeHidden: false);
        var constraints = TableConstraints.Read(info, columns, table, GetTables(), LookupTable);
        return TableDdlGenerator.CreateTable(info, columns, constraints);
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
