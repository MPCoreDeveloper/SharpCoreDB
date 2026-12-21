// <copyright file="SqlParser.DML.Returning.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

/// <summary>
/// SqlParser partial — RETURNING clause helpers for INSERT, UPDATE, DELETE.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Strips a trailing RETURNING clause from a DML statement and returns the
    /// requested items, each an expression with an optional alias. Returns <c>null</c> when no RETURNING clause exists.
    /// </summary>
    /// <param name="sql">The original SQL string.</param>
    /// <param name="sqlWithoutReturning">The SQL with the RETURNING clause removed.</param>
    /// <returns>Ordered list of the items (or <c>*</c>) to project, or <c>null</c>.</returns>
    private static List<string>? TryExtractReturningColumns(string sql, out string sqlWithoutReturning)
    {
        var returningIndex = sql.IndexOf(" RETURNING ", StringComparison.OrdinalIgnoreCase);
        if (returningIndex < 0)
        {
            sqlWithoutReturning = sql;
            return null;
        }

        sqlWithoutReturning = sql[..returningIndex].TrimEnd().TrimEnd(';');
        var returningPart = sql[(returningIndex + " RETURNING ".Length)..].Trim().TrimEnd(';');

        // Split at the top level only: a comma inside a call (coalesce(a, 0)) or a string literal is part of its item.
        return [.. SplitTopLevel(returningPart, ',').Select(c => c.Trim()).Where(c => c.Length != 0)];
    }

    /// <summary>
    /// Projects a set of rows through a RETURNING list, as SQLite does: <c>*</c> is every column, a column is its
    /// value, and any other expression (<c>qty * 2</c>, <c>upper(name)</c>) is evaluated over the row. An item is named
    /// by its alias (<c>AS x</c> or just <c>x</c>), or else by its text. The list used to be read as column names
    /// only, so an alias or an expression returned rows without a value.
    /// </summary>
    private static List<Dictionary<string, object>> ProjectReturningRows(
        List<Dictionary<string, object>> rows,
        List<string> returningColumns)
    {
        if (returningColumns.Count == 1 && returningColumns[0] == "*")
        {
            // `*` is the declared columns: the hidden ones (the ULID _rowid, the integer rowid) stay out, as in SELECT *.
            return [.. rows.Select(static r => new Dictionary<string, object>(
                r.Where(static pair => !Constants.PersistenceConstants.IsHiddenInternalColumnName(pair.Key)), StringComparer.OrdinalIgnoreCase))];
        }

        var items = returningColumns.ConvertAll(ReturningItem.Read);
        var result = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            var projected = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                item.Project(row, projected);
            }

            result.Add(projected);
        }

        return result;
    }

    /// <summary>
    /// Refuses a RETURNING list that names a column the table does not have, before the statement changes a row, as
    /// SQLite does when it prepares the statement. Only plain names are checked; an expression is checked when it runs.
    /// </summary>
    private static void ThrowIfUnknownReturningColumn(List<string> returningColumns, Interfaces.ITable table)
    {
        foreach (var text in returningColumns)
        {
            var item = ReturningItem.Read(text);
            if (item.Node is not null || item.Expression == "*" || item.Expression.EndsWith(".*", StringComparison.Ordinal))
            {
                continue;
            }

            var name = SqlIdentifierScanner.IdentifierText(item.Expression[(item.Expression.LastIndexOf('.') + 1)..]);
            if (!table.Columns.Exists(column => column.Equals(name, StringComparison.OrdinalIgnoreCase)) && !IsRowIdName(name))
            {
                throw new InvalidOperationException($"no such column: {item.Expression}");
            }
        }
    }

    /// <summary>One item of a RETURNING list: <c>*</c>, a column, or an expression, with the name it returns under.</summary>
    /// <param name="Name">The name the value is returned under.</param>
    /// <param name="Expression">The item's expression text.</param>
    /// <param name="Node">The parsed expression, when the text is not a plain column of the row.</param>
    private sealed record ReturningItem(string Name, string Expression, SqlScalarExpression.Node? Node)
    {
        /// <summary>Reads one item of the list.</summary>
        internal static ReturningItem Read(string text)
        {
            var item = SplitSelectItem(text, 0, text.Length);
            var expression = text[item.ExpressionStart..item.ExpressionEnd].Trim();
            var node = SqlScalarExpression.TryParse(expression, out var parsed) && !SqlScalarExpression.IsColumn(parsed)
                ? parsed
                : null;
            return new ReturningItem(item.Alias ?? expression, expression, node);
        }

        /// <summary>Adds the item's value for <paramref name="row"/> to <paramref name="projected"/>.</summary>
        internal void Project(Dictionary<string, object> row, Dictionary<string, object> projected)
        {
            if (Expression == "*")
            {
                foreach (var (column, value) in row)
                {
                    if (!Constants.PersistenceConstants.IsHiddenInternalColumnName(column))
                    {
                        projected[column] = value;
                    }
                }

                return;
            }

            if (Node is null)
            {
                var column = Expression.Contains('.') && !TryGetValueIgnoreCase(row, Expression, out _)
                    ? Expression[(Expression.LastIndexOf('.') + 1)..]
                    : Expression;
                if (TryGetValueIgnoreCase(row, SqlIdentifierScanner.IdentifierText(column), out var value))
                {
                    projected[Name] = value ?? DBNull.Value;
                }

                return;
            }

            projected[Name] = SqlScalarExpression.Evaluate(Node, row) ?? DBNull.Value;
        }
    }

    /// <summary>
    /// Case-insensitive dictionary value lookup.
    /// </summary>
    private static bool TryGetValueIgnoreCase(
        Dictionary<string, object> row,
        string key,
        out object? value)
    {
        if (row.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var kv in row)
        {
            if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}
