// <copyright file="ForeignKeyRenames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;

/// <summary>
/// Keeps foreign keys pointing at a table or column that <c>ALTER TABLE … RENAME</c> renames, for both storage layouts,
/// as SQLite rewrites them: <c>RENAME TO</c> changes every key that references the table, and <c>RENAME COLUMN</c>
/// changes the table's own key columns and every key that references the column. Before this a renamed parent left its
/// children's keys naming a table or column that no longer existed, so the keys stopped being checked (or every insert
/// failed), and CASCADE no longer reached the children.
/// </summary>
internal static class ForeignKeyRenames
{
    /// <summary>Points every foreign key that references <paramref name="oldName"/> at <paramref name="newName"/>.</summary>
    /// <param name="tables">All tables of the database, the renamed one included under its new name.</param>
    /// <param name="oldName">The table's previous name.</param>
    /// <param name="newName">The table's new name.</param>
    /// <returns>The tables whose foreign keys changed, so the caller can persist them.</returns>
    internal static List<ITable> TableRenamed(IEnumerable<ITable> tables, string oldName, string newName)
    {
        List<ITable> changed = [];
        foreach (var table in tables)
        {
            bool tableChanged = false;
            foreach (var foreignKey in table.ForeignKeys)
            {
                if (foreignKey.ReferencedTable.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                {
                    foreignKey.ReferencedTable = newName;
                    tableChanged = true;
                }
            }

            if (tableChanged)
            {
                changed.Add(table);
            }
        }

        return changed;
    }

    /// <summary>
    /// Renames a column in the foreign keys: in <paramref name="table"/>'s own key columns and in every key that
    /// references <paramref name="table"/>'s column (a self-reference included).
    /// </summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="table">The table whose column was renamed.</param>
    /// <param name="tableName">The table's catalog name.</param>
    /// <param name="oldColumn">The column's previous name.</param>
    /// <param name="newColumn">The column's new name.</param>
    /// <returns>The tables whose foreign keys changed, <paramref name="table"/> included when its own keys changed.</returns>
    internal static List<ITable> ColumnRenamed(
        IEnumerable<ITable> tables, ITable table, string tableName, string oldColumn, string newColumn)
    {
        List<ITable> changed = [];
        foreach (var foreignKey in table.ForeignKeys)
        {
            if (foreignKey.HasKeyColumn(oldColumn))
            {
                foreignKey.RenameKeyColumn(oldColumn, newColumn);
                AddOnce(changed, table);
            }
        }

        foreach (var candidate in tables)
        {
            foreach (var foreignKey in candidate.ForeignKeys)
            {
                if (foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase) &&
                    !foreignKey.ReferencesPrimaryKey &&
                    ContainsIgnoreCase(foreignKey.ReferencedKeyColumns, oldColumn))
                {
                    foreignKey.RenameReferencedColumn(oldColumn, newColumn);
                    AddOnce(changed, candidate);
                }
            }
        }

        return changed;
    }

    private static bool ContainsIgnoreCase(IReadOnlyList<string> values, string value)
    {
        foreach (var candidate in values)
        {
            if (candidate.Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddOnce(List<ITable> tables, ITable table)
    {
        if (!tables.Contains(table))
        {
            tables.Add(table);
        }
    }
}
