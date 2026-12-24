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
            // A key with a NULL in any of its columns references nothing (SQLite's MATCH SIMPLE).
            if (!TryGetKey(row, foreignKey.KeyColumns, out var values))
            {
                continue;
            }

            var parent = FindTable(tables, foreignKey.ReferencedTable);
            if (parent is null)
            {
                continue; // the referenced table is not in this database
            }

            var referenced = ReferencedColumns(table, parent, foreignKey);
            if (parent.Select(KeyWhere(referenced, values)).Count == 0)
            {
                throw Violation(table, foreignKey, referenced, values);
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

    /// <summary>
    /// Checks the rows a table already holds against a foreign key that <c>ALTER TABLE … ADD FOREIGN KEY</c> is about to
    /// add, as PostgreSQL validates a new constraint: every key without a NULL must exist in the referenced table, or the
    /// statement is refused and the constraint is not added.
    /// </summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="table">The table that declares the key.</param>
    /// <param name="tableName">The catalog name of that table, for the message.</param>
    /// <param name="foreignKey">The key about to be added.</param>
    /// <param name="constraintName">The name the constraint will be reported under, for the message.</param>
    /// <exception cref="InvalidOperationException">A stored row references a key that does not exist.</exception>
    internal static void ValidateExistingRows(
        Dictionary<string, ITable> tables, ITable table, string tableName, ForeignKeyConstraint foreignKey, string constraintName)
    {
        var parent = FindTable(tables, foreignKey.ReferencedTable)
            ?? throw new InvalidOperationException($"relation \"{foreignKey.ReferencedTable}\" does not exist");
        var referenced = ReferencedColumns(table, parent, foreignKey);
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in table.Select(null, null, true, false))
        {
            if (!TryGetKey(row, foreignKey.KeyColumns, out var values))
            {
                continue; // a key with a NULL references nothing (MATCH SIMPLE)
            }

            var where = KeyWhere(referenced, values);
            if (checkedKeys.Add(where) && parent.Select(where).Count == 0)
            {
                throw new InvalidOperationException(
                    $"insert or update on table \"{tableName}\" violates foreign key constraint \"{constraintName}\": " +
                    $"Key ({string.Join(", ", foreignKey.KeyColumns)})=({string.Join(", ", Array.ConvertAll(values, item => Convert.ToString(item, CultureInfo.InvariantCulture)))}) " +
                    $"is not present in table \"{foreignKey.ReferencedTable}\".");
            }
        }
    }

    /// <summary>
    /// The parent columns a foreign key references, resolved now (see <see cref="ReferencedColumns"/>), for the
    /// dependency check of <c>ALTER TABLE … DROP CONSTRAINT</c>.
    /// </summary>
    /// <param name="child">The table that declares the key.</param>
    /// <param name="parent">The referenced table.</param>
    /// <param name="foreignKey">The key.</param>
    /// <returns>The referenced columns, or an empty list when they cannot be resolved.</returns>
    internal static IReadOnlyList<string> TryResolveReferencedColumns(ITable child, ITable parent, ForeignKeyConstraint foreignKey)
    {
        try
        {
            return ReferencedColumns(child, parent, foreignKey);
        }
        catch (InvalidOperationException)
        {
            return []; // a mismatched key references no key of the parent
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

                var referenced = ReferencedColumns(child, table, foreignKey);
                foreach (var parentRow in parentRows)
                {
                    if (!TryGetKey(parentRow, referenced, out var values))
                    {
                        continue;
                    }

                    var childWhere = KeyWhere(foreignKey.KeyColumns, values);
                    switch (foreignKey.OnDelete)
                    {
                        case FkAction.Cascade:
                            if (child.Select(childWhere).Count > 0)
                            {
                                cascades.Add((child, childName, childWhere));
                            }

                            break;
                        case FkAction.SetNull:
                            child.Update(childWhere, NullKey(foreignKey.KeyColumns));
                            break;
                        default:
                            if (child.Select(childWhere).Count > 0)
                            {
                                throw Violation(child, foreignKey, referenced, values);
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
    /// <param name="setDefaults">
    /// The statement's <c>col = DEFAULT</c> values, when its SET list may hold one: the new key a row takes is the one the
    /// write will store.
    /// </param>
    internal static void BeforeUpdate(
        Dictionary<string, ITable> tables,
        string tableName,
        ITable table,
        string? whereClause,
        string setList,
        SqlSetDefault? setDefaults = null)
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

        ValidateOwnForeignKeys(tables, table, whereClause, assignments, setDefaults);

        List<(ITable Child, IReadOnlyList<string> Columns, string Where, object?[] NewValues)> pending = [];
        foreach (var (_, child) in tables)
        {
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (foreignKey.ReferencedTable.Equals(tableName, StringComparison.OrdinalIgnoreCase) &&
                    AssignsAny(assignments, ReferencedColumns(child, table, foreignKey)))
                {
                    CollectReferencedKeyUpdates(table, whereClause, assignments, child, foreignKey, pending, setDefaults);
                }
            }
        }

        foreach (var (child, columns, columnWhere, newValues) in pending)
        {
            var values = new Dictionary<string, object>(columns.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < columns.Count; i++)
            {
                values[columns[i]] = CoerceForColumn(child, columns[i], newValues[i])!;
            }

            child.Update(columnWhere, values);
        }
    }

    /// <summary>
    /// Collects the child-row changes an update of a referenced key makes: CASCADE writes the new key, SET NULL clears
    /// it, and RESTRICT / NO ACTION refuse the update while a child row references the old key.
    /// </summary>
    private static void CollectReferencedKeyUpdates(
        ITable table,
        string? whereClause,
        List<(string Column, string Expression)> assignments,
        ITable child,
        ForeignKeyConstraint foreignKey,
        List<(ITable Child, IReadOnlyList<string> Columns, string Where, object?[] NewValues)> pending,
        SqlSetDefault? setDefaults)
    {
        var referenced = ReferencedColumns(child, table, foreignKey);
        Func<string, Dictionary<string, object>, object>? defaultOf = setDefaults is null ? null : setDefaults.ReferencedKeyValue;
        foreach (var parentRow in SelectRows(table, whereClause))
        {
            if (!TryGetKey(parentRow, referenced, out var oldValues))
            {
                continue;
            }

            var newValues = NewKey(referenced, assignments, parentRow, defaultOf);
            if (KeyUnchanged(oldValues, newValues))
            {
                continue;
            }

            var childWhere = KeyWhere(foreignKey.KeyColumns, oldValues);
            if (child.Select(childWhere).Count == 0)
            {
                continue;
            }

            switch (foreignKey.OnUpdate)
            {
                case FkAction.Cascade:
                    pending.Add((child, foreignKey.KeyColumns, childWhere, newValues));
                    break;
                case FkAction.SetNull:
                    pending.Add((child, foreignKey.KeyColumns, childWhere, new object?[referenced.Count]));
                    break;
                default:
                    throw Violation(child, foreignKey, referenced, oldValues);
            }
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
        List<(string Column, string Expression)> assignments,
        SqlSetDefault? setDefaults)
    {
        if (table.ForeignKeys.Count == 0)
        {
            return;
        }

        Func<string, Dictionary<string, object>, object>? defaultOf = setDefaults is null
            ? null
            : (column, row) => setDefaults.ValueFor(table.Columns.FindIndex(c => c.Equals(column, StringComparison.OrdinalIgnoreCase)), row);

        foreach (var foreignKey in table.ForeignKeys)
        {
            if (!AssignsAny(assignments, foreignKey.KeyColumns))
            {
                continue;
            }

            if (FindTable(tables, foreignKey.ReferencedTable) is { } parent)
            {
                ValidateUpdatedRows(table, parent, foreignKey, whereClause, assignments, defaultOf);
            }
        }
    }

    /// <summary>
    /// Refuses the update when a row it changes would reference a parent key that does not exist: the row's key after
    /// the update is the assigned columns' new values and the others' current ones; a key with a NULL part is not
    /// checked.
    /// </summary>
    private static void ValidateUpdatedRows(
        ITable table,
        ITable parent,
        ForeignKeyConstraint foreignKey,
        string? whereClause,
        List<(string Column, string Expression)> assignments,
        Func<string, Dictionary<string, object>, object>? defaultOf)
    {
        foreach (var row in SelectRows(table, whereClause))
        {
            var values = NewKey(foreignKey.KeyColumns, assignments, row, defaultOf);
            if (Array.Exists(values, value => value is null or DBNull))
            {
                continue;
            }

            var referenced = ReferencedColumns(table, parent, foreignKey);
            if (parent.Select(KeyWhere(referenced, values)).Count == 0)
            {
                throw Violation(table, foreignKey, referenced, values);
            }
        }
    }


    private static List<Dictionary<string, object>> SelectRows(ITable table, string? whereClause) =>
        string.IsNullOrWhiteSpace(whereClause) ? table.Select(null) : table.Select(whereClause);

    /// <summary>Finds a table by its catalog key or its own name, case ignored.</summary>
    /// <param name="tables">All tables of the database.</param>
    /// <param name="name">The table name.</param>
    /// <returns>The table, or <see langword="null"/>.</returns>
    internal static ITable? FindTable(Dictionary<string, ITable> tables, string name)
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

    /// <summary>
    /// The parent columns a foreign key references: the columns it names, or — for <c>REFERENCES p</c> with no column
    /// list — the parent's primary key, as SQLite resolves it when the statement runs (so a renamed key column is
    /// followed). A parent without a declared primary key of as many columns is SQLite's "foreign key mismatch".
    /// </summary>
    private static IReadOnlyList<string> ReferencedColumns(ITable child, ITable parent, ForeignKeyConstraint foreignKey)
    {
        if (!foreignKey.ReferencesPrimaryKey)
        {
            return foreignKey.ReferencedKeyColumns;
        }

        IReadOnlyList<int> ordinals = parent.HasInternalRowId ? [] : parent.PrimaryKeyOrdinals;
        if (ordinals.Count != foreignKey.KeyColumns.Count)
        {
            throw new InvalidOperationException(
                $"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"");
        }

        var columns = new string[ordinals.Count];
        for (int i = 0; i < ordinals.Count; i++)
        {
            columns[i] = parent.Columns[ordinals[i]];
        }

        return columns;
    }

    private static InvalidOperationException Violation(
        ITable table, ForeignKeyConstraint foreignKey, IReadOnlyList<string> referenced, object?[] values)
    {
        // A single-column key keeps the message it always had; a composite one lists its columns and values.
        var value = values.Length == 1
            ? Literal(values[0]!)
            : "(" + string.Join(", ", Array.ConvertAll(values, item => Literal(item!))) + ")";
        return new($"FOREIGN KEY constraint failed: '{table.Name}'.'{string.Join(", ", foreignKey.KeyColumns)}' references " +
            $"'{foreignKey.ReferencedTable}'.'{string.Join(", ", referenced)}' value {value}, which does not exist.");
    }

    /// <summary>Reads a key's values from a row; <c>false</c> when a column is missing or any value is NULL.</summary>
    private static bool TryGetKey(Dictionary<string, object> row, IReadOnlyList<string> columns, out object?[] values)
    {
        values = new object?[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            if (!TryGetValue(row, columns[i], out var value) || value is null or DBNull)
            {
                return false;
            }

            values[i] = value;
        }

        return true;
    }

    /// <summary>The WHERE clause that matches a key: <c>a = 1 AND b = 2</c>.</summary>
    private static string KeyWhere(IReadOnlyList<string> columns, object?[] values)
    {
        if (columns.Count == 1)
        {
            return $"{columns[0]} = {Literal(values[0]!)}";
        }

        var builder = new StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(" AND ");
            }

            builder.Append(columns[i]).Append(" = ").Append(Literal(values[i]!));
        }

        return builder.ToString();
    }

    /// <summary>The update that clears every column of a key.</summary>
    private static Dictionary<string, object> NullKey(IReadOnlyList<string> columns)
    {
        var values = new Dictionary<string, object>(columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            values[column] = null!;
        }

        return values;
    }

    /// <summary>Whether the SET list assigns any of <paramref name="columns"/>.</summary>
    private static bool AssignsAny(List<(string Column, string Expression)> assignments, IReadOnlyList<string> columns)
    {
        foreach (var column in columns)
        {
            if (FindAssignment(assignments, column) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A key's values after an update: each assigned column evaluated on the row (<c>DEFAULT</c> through
    /// <paramref name="defaultOf"/>), the others as they are.
    /// </summary>
    private static object?[] NewKey(
        IReadOnlyList<string> columns,
        List<(string Column, string Expression)> assignments,
        Dictionary<string, object> row,
        Func<string, Dictionary<string, object>, object>? defaultOf)
    {
        var values = new object?[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            values[i] = FindAssignment(assignments, columns[i]) switch
            {
                null => TryGetValue(row, columns[i], out var current) ? current : null,
                var expression when defaultOf is not null && SqlSetDefault.IsDefaultKeyword(expression) => defaultOf(columns[i], row),
                var expression => Evaluate(expression, row),
            };
        }

        return values;
    }

    /// <summary>Whether an update leaves a key as it was: every new value present and equal to the old one.</summary>
    private static bool KeyUnchanged(object?[] oldValues, object?[] newValues)
    {
        for (int i = 0; i < oldValues.Length; i++)
        {
            if (newValues[i] is null or DBNull || !ValuesEqual(oldValues[i]!, newValues[i]!))
            {
                return false;
            }
        }

        return true;
    }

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

