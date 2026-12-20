// <copyright file="SqlForeignKeyEnforcement.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>
/// Enforces foreign keys through SQL (issue #789, item D1): an INSERT whose foreign-key value does not exist in the
/// referenced table is rejected, and deleting or updating a referenced key applies the constraint's referential action
/// — CASCADE, SET NULL, or rejection for RESTRICT / NO ACTION. One implementation for both storage layouts: it runs on
/// the table interfaces the shared parser already holds.
/// </summary>
internal static class SqlForeignKeyEnforcement
{
    private const int MaxCascadeDepth = 32;

    /// <summary>Validates one row about to be inserted against the table's foreign keys.</summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="table">The table the row goes into.</param>
    /// <param name="row">The row to validate.</param>
    internal static void ValidateInsert(Dictionary<string, ITable> tables, ITable table, Dictionary<string, object> row)
    {
        if (table.ForeignKeys.Count == 0)
        {
            return;
        }

        foreach (var foreignKey in table.ForeignKeys)
        {
            if (!TryGetValue(row, foreignKey.ColumnName, out var value) || value is null or DBNull)
            {
                continue; // a NULL foreign key references nothing
            }

            var parent = FindTable(tables, foreignKey.ReferencedTable);
            if (parent is null)
            {
                continue; // the referenced table is not in this database
            }

            if (parent.Select($"{foreignKey.ReferencedColumn} = {Literal(value)}").Count == 0)
            {
                throw Violation(table, foreignKey, value);
            }
        }
    }

    /// <summary>Validates every row of an insert batch before any row is written.</summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="table">The table the rows go into.</param>
    /// <param name="rows">The rows to validate.</param>
    internal static void ValidateInsertBatch(
        Dictionary<string, ITable> tables, ITable table, List<Dictionary<string, object>> rows)
    {
        if (table.ForeignKeys.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            ValidateInsert(tables, table, row);
        }
    }

    /// <summary>Applies the <c>ON DELETE</c> actions of the rows about to be deleted from <paramref name="table"/>.</summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="tableName">The catalog name of the table the rows are deleted from.</param>
    /// <param name="table">The table the rows are deleted from.</param>
    /// <param name="whereClause">The statement's WHERE clause, or empty/null for a full delete.</param>
    internal static void BeforeDelete(
        Dictionary<string, ITable> tables, string tableName, ITable table, string? whereClause)
    {
        // A table no other table references pays one scan of the foreign-key lists and allocates nothing — the
        // batch allocation canary runs deletes on tables without foreign keys.
        if (HasChildForeignKeys(tables, tableName))
        {
            BeforeDelete(tables, tableName, table, whereClause, depth: 0);
        }
    }

    private static bool HasChildForeignKeys(Dictionary<string, ITable> tables, string tableName)
    {
        foreach (var (_, child) in tables)
        {
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void BeforeDelete(
        Dictionary<string, ITable> tables, string tableName, ITable table, string? whereClause, int depth)
    {
        if (depth > MaxCascadeDepth)
        {
            throw new InvalidOperationException(
                $"FOREIGN KEY cascade from '{tableName}' exceeds the supported depth ({MaxCascadeDepth}).");
        }

        var parentRows = SelectRows(table, whereClause);
        if (parentRows.Count == 0)
        {
            return;
        }

        List<(ITable Child, string ChildName, string Where)> cascades = [];
        foreach (var (childName, child) in tables)
        {
            if (child.ForeignKeys.Count == 0)
            {
                continue;
            }

            foreach (var foreignKey in child.ForeignKeys)
            {
                if (!foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var parentRow in parentRows)
                {
                    if (!TryGetValue(parentRow, foreignKey.ReferencedColumn, out var value) ||
                        value is null or DBNull)
                    {
                        continue;
                    }

                    var childWhere = $"{foreignKey.ColumnName} = {Literal(value)}";
                    switch (foreignKey.OnDelete)
                    {
                        case FkAction.Cascade:
                            if (child.Select(childWhere).Count > 0)
                            {
                                cascades.Add((child, childName, childWhere));
                            }

                            break;
                        case FkAction.SetNull:
                            child.Update(childWhere, new Dictionary<string, object> { [foreignKey.ColumnName] = null! });
                            break;
                        default:
                            if (child.Select(childWhere).Count > 0)
                            {
                                throw Violation(child, foreignKey, value);
                            }

                            break;
                    }
                }
            }
        }

        foreach (var (child, childName, childWhere) in cascades)
        {
            BeforeDelete(tables, childName, child, childWhere, depth + 1);
            child.Delete(childWhere);
        }
    }

    /// <summary>Applies the <c>ON UPDATE</c> / own-key checks of a statement before it writes.</summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="tableName">The catalog name of the updated table.</param>
    /// <param name="table">The updated table.</param>
    /// <param name="whereClause">The statement's WHERE clause, or empty/null for a full update.</param>
    /// <param name="setList">The statement's SET list (<c>col = expr, …</c>).</param>
    internal static void BeforeUpdate(
        Dictionary<string, ITable> tables,
        string tableName,
        ITable table,
        string? whereClause,
        string setList)
    {
        // A table neither holding nor referenced by a foreign key pays one scan and allocates nothing: the SET list
        // is only parsed when a foreign key can react to the update.
        if (!HasForeignKeyWork(tables, tableName, table))
        {
            return;
        }

        List<(string Column, string Expression)> assignments = ParseAssignments(setList);
        if (assignments.Count == 0)
        {
            return;
        }

        ValidateOwnForeignKeys(tables, table, whereClause, assignments);

        List<(ITable Child, string Column, string Where, object? NewValue)> pending = [];
        foreach (var (_, child) in tables)
        {
            if (child.ForeignKeys.Count == 0)
            {
                continue;
            }

            foreach (var foreignKey in child.ForeignKeys)
            {
                if (!foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var expression = FindAssignment(assignments, foreignKey.ReferencedColumn);
                if (expression is null)
                {
                    continue;
                }

                foreach (var parentRow in SelectRows(table, whereClause))
                {
                    if (!TryGetValue(parentRow, foreignKey.ReferencedColumn, out var oldValue) ||
                        oldValue is null or DBNull)
                    {
                        continue;
                    }

                    var newValue = Evaluate(expression, parentRow);
                    if (newValue is not null and not DBNull && ValuesEqual(oldValue, newValue))
                    {
                        continue;
                    }

                    var childWhere = $"{foreignKey.ColumnName} = {Literal(oldValue)}";
                    if (child.Select(childWhere).Count == 0)
                    {
                        continue;
                    }

                    switch (foreignKey.OnUpdate)
                    {
                        case FkAction.Cascade:
                            pending.Add((child, foreignKey.ColumnName, childWhere, newValue));
                            break;
                        case FkAction.SetNull:
                            pending.Add((child, foreignKey.ColumnName, childWhere, null));
                            break;
                        default:
                            throw Violation(child, foreignKey, oldValue);
                    }
                }
            }
        }

        foreach (var (child, column, columnWhere, newValue) in pending)
        {
            child.Update(
                columnWhere,
                new Dictionary<string, object> { [column] = CoerceForColumn(child, column, newValue)! });
        }
    }

    /// <summary>Coerces a computed key value to the child column's declared type, as an INSERT would.</summary>
    private static object? CoerceForColumn(ITable table, string column, object? value)
    {
        if (value is null or DBNull)
        {
            return value;
        }

        int index = table.Columns.FindIndex(candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index < table.ColumnTypes.Count
            ? TypeConverter.CoerceToType(value, table.ColumnTypes[index])
            : value;
    }

    private static bool HasForeignKeyWork(Dictionary<string, ITable> tables, string tableName, ITable table)
    {
        if (table.ForeignKeys.Count > 0)
        {
            return true;
        }

        foreach (var (_, candidate) in tables)
        {
            foreach (var foreignKey in candidate.ForeignKeys)
            {
                if (foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void ValidateOwnForeignKeys(
        Dictionary<string, ITable> tables,
        ITable table,
        string? whereClause,
        List<(string Column, string Expression)> assignments)
    {
        if (table.ForeignKeys.Count == 0)
        {
            return;
        }

        foreach (var foreignKey in table.ForeignKeys)
        {
            var expression = FindAssignment(assignments, foreignKey.ColumnName);
            if (expression is null)
            {
                continue;
            }

            var parent = FindTable(tables, foreignKey.ReferencedTable);
            if (parent is null)
            {
                continue;
            }

            foreach (var row in SelectRows(table, whereClause))
            {
                var newValue = Evaluate(expression, row);
                if (newValue is null or DBNull)
                {
                    continue;
                }

                if (parent.Select($"{foreignKey.ReferencedColumn} = {Literal(newValue)}").Count == 0)
                {
                    throw Violation(table, foreignKey, newValue);
                }
            }
        }
    }


    private static List<Dictionary<string, object>> SelectRows(ITable table, string? whereClause) =>
        string.IsNullOrWhiteSpace(whereClause) ? table.Select(null) : table.Select(whereClause);

    private static ITable? FindTable(Dictionary<string, ITable> tables, string name)
    {
        if (tables.TryGetValue(name, out var table))
        {
            return table;
        }

        foreach (var (key, candidate) in tables)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TryGetValue(Dictionary<string, object> row, string column, out object? value)
    {
        if (row.TryGetValue(column, out var found))
        {
            value = found;
            return true;
        }

        foreach (var (key, candidate) in row)
        {
            if (key.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string? FindAssignment(List<(string Column, string Expression)> assignments, string column)
    {
        foreach (var (candidate, expression) in assignments)
        {
            if (candidate.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return expression;
            }
        }

        return null;
    }

    private static object? Evaluate(string expression, Dictionary<string, object> row)
    {
        if (!SqlScalarExpression.TryParse(expression, out var node))
        {
            throw new InvalidOperationException($"Unsupported SET expression on a referenced key: {expression}");
        }

        return SqlScalarExpression.Evaluate(node, row);
    }

    private static bool ValuesEqual(object left, object right)
    {
        if (IsNumeric(left) && IsNumeric(right))
        {
            try
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture) ==
                    Convert.ToDecimal(right, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                // fall through to the textual comparison
            }
        }

        return string.Equals(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool IsNumeric(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static string Literal(object value) => value switch
    {
        bool flag => flag ? "TRUE" : "FALSE",
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => "'" + value.ToString()!.Replace("'", "''", StringComparison.Ordinal) + "'",
    };

    private static InvalidOperationException Violation(ITable table, ForeignKeyConstraint foreignKey, object value) =>
        new($"FOREIGN KEY constraint failed: '{table.Name}'.'{foreignKey.ColumnName}' references " +
            $"'{foreignKey.ReferencedTable}'.'{foreignKey.ReferencedColumn}' value {Literal(value)}, which does not exist.");

    private static List<(string Column, string Expression)> ParseAssignments(string setList)
    {
        List<(string Column, string Expression)> assignments = [];
        foreach (var part in SplitTopLevel(setList))
        {
            int equals = FindTopLevelChar(part, '=', 0);
            if (equals <= 0)
            {
                continue;
            }

            var column = part[..equals].Trim().Trim('"', '`', '[', ']');
            var expression = part[(equals + 1)..].Trim();
            if (column.Length > 0 && expression.Length > 0)
            {
                assignments.Add((column, expression));
            }
        }

        return assignments;
    }

    private static List<string> SplitTopLevel(string text)
    {
        List<string> parts = [];
        int start = 0;
        while (true)
        {
            int split = FindTopLevelChar(text, ',', start);
            if (split < 0)
            {
                parts.Add(text[start..].Trim());
                return parts;
            }

            parts.Add(text[start..split].Trim());
            start = split + 1;
        }
    }

    private static int FindTopLevelChar(string text, char target, int start)
    {
        int depth = 0;
        int index = start;
        while (index < text.Length)
        {
            char c = text[index];
            if (c is '\'' or '"' or '`')
            {
                int next = SqlLiteralScanner.SkipLiteral(text.AsSpan(), index);
                if (next < 0)
                {
                    return -1;
                }

                index = next;
                continue;
            }

            if (c == '(')
            {
                depth++;
                index++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                index++;
                continue;
            }

            if (depth == 0 && c == target)
            {
                return index;
            }

            index++;
        }

        return -1;
    }
}

