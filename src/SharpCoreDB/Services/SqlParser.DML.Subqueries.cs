// <copyright file="SqlParser.DML.Subqueries.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: an UPDATE or DELETE whose WHERE or SET value holds a subquery.
/// <para>
/// The text path hands the WHERE to the table's own evaluator and reads each SET value as a literal or a row expression;
/// neither reads a subquery. <c>id IN (SELECT aid FROM b)</c> matched no row, <c>NOT IN (SELECT …)</c> matched every row,
/// <c>SET name = (SELECT MAX(v) FROM b)</c> stored the text of the subquery, and <c>EXISTS (…)</c> or an integer column set
/// from <c>(SELECT 9)</c> was refused. Such a statement is now parsed in full and answered by the AST evaluator, row by
/// row, as a SELECT's WHERE and select list are: a correlated subquery reads the row being changed, and one that reads
/// nothing from it runs once per statement.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Whether <paramref name="text"/> holds a subquery: the keyword SELECT outside string literals and quoted identifiers.
    /// </summary>
    /// <param name="text">A WHERE clause or SET list.</param>
    /// <returns><see langword="true"/> when the text holds a subquery.</returns>
    internal static bool ContainsSubquery(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i); // the index after the closing quote
            }
            else if ((c is 'S' or 's') &&
                (i == 0 || !IsIdentifierChar(text[i - 1])) &&
                string.Compare(text, i, SqlConstants.SELECT, 0, 6, StringComparison.OrdinalIgnoreCase) == 0 &&
                (i + 6 == text.Length || !IsIdentifierChar(text[i + 6])))
            {
                return true;
            }
            else
            {
                i++;
            }
        }

        return false;

        static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
    }

    /// <summary>
    /// Executes an UPDATE whose WHERE or SET value holds a subquery: the WHERE is the AST evaluator's row predicate, each
    /// SET value that is not a literal is computed per row by the same evaluator, and the table runs its usual update
    /// (every value computed and checked before the first row is written).
    /// </summary>
    /// <param name="sql">The statement without its RETURNING clause.</param>
    /// <param name="tableName">The table the statement names.</param>
    /// <param name="table">The table.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <param name="executor">
    /// The executor of a WITH clause that precedes the UPDATE, when there is one (its CTEs are in scope for the WHERE and
    /// SET subqueries); otherwise a new one is made.
    /// </param>
    /// <param name="returningColumns">The RETURNING columns, when the statement has the clause.</param>
    /// <param name="setDefaults">
    /// The statement's <c>col = DEFAULT</c> values, shared with the foreign-key check that ran before; a new one is made
    /// when the SET list holds the keyword and none was passed.
    /// </param>
    private void ExecuteUpdateThroughAst(
        string sql,
        string tableName,
        ITable table,
        IWAL? wal,
        AstExecutor? executor = null,
        List<string>? returningColumns = null,
        SqlSetDefault? setDefaults = null,
        int? rowLimit = null)
    {
        if (ParseStrictWithEnhancedParser(sql) is not UpdateNode node)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected an UPDATE: {sql}", sql);
        }

        executor ??= new AstExecutor(this.tables, noEncrypt: false)
        {
            ReadsHiddenColumns = _readsHiddenColumns,
            ReadOncePerStatement = true,
            ColumnCollation = ColumnCollationReader(table),
        };
        var updates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var computed = new List<KeyValuePair<string, Func<Dictionary<string, object>, object?>>>();
        foreach (var (assigned, expression) in node.Assignments)
        {
            var column = SqlIdentifierScanner.IdentifierText(assigned);
            var colIndex = table.Columns.IndexOf(column);
            if (colIndex < 0)
            {
                throw new InvalidOperationException(
                    $"Column '{column}' does not exist in table '{tableName}' (UPDATE SET list).");
            }

            var type = table.ColumnTypes[colIndex];
            if (SqlSetDefault.IsDefaultExpression(expression) && SqlSetDefault.Applies(table, colIndex))
            {
                // Drawn once per row (by its key), so the RETURNING projection below sees the value the write stored.
                computed.Add(new(column, (setDefaults ??= new SqlSetDefault(table)).For(colIndex)));
            }
            else if (expression is LiteralNode literal)
            {
                updates[column] = ConvertParameterValue(literal.Value, type);
            }
            else
            {
                computed.Add(new(column, row => ConvertParameterValue(executor.EvaluateRowValue(expression, row, tableName), type)));
            }
        }

        var where = node.Where;

        // Issue #941: UPDATE TOP (n) whose WHERE or SET holds a subquery — every consumer gets its own counting
        // predicate wrapper, so the RETURNING pre-pass and the write each see at most n matched rows.
        Func<Dictionary<string, object>, bool> Matches() =>
            rowLimit is { } limit
                ? LimitPredicate(row => executor.MatchesWhere(where, row, tableName), limit)
                : row => executor.MatchesWhere(where, row, tableName);

        List<Dictionary<string, object>>? matchedRows = null;
        string? keyColumn = null;
        List<string>? newKeys = null;
        if (returningColumns is not null)
        {
            matchedRows = table.Select(null, null, true, false)
                .Where(Matches())
                .ToList();
            if (table.PrimaryKeyIndex >= 0 && table.PrimaryKeyIndex < table.Columns.Count)
            {
                keyColumn = table.Columns[table.PrimaryKeyIndex];
                newKeys = new List<string>(matchedRows.Count);
                foreach (var row in matchedRows)
                {
                    object? key = row.TryGetValue(keyColumn, out var oldKey) ? oldKey : null;
                    if (updates.TryGetValue(keyColumn, out var constantKey))
                    {
                        key = constantKey;
                    }
                    else
                    {
                        foreach (var (column, compute) in computed)
                        {
                            if (column.Equals(keyColumn, StringComparison.OrdinalIgnoreCase))
                            {
                                key = compute(row);
                                break;
                            }
                        }
                    }

                    newKeys.Add(KeyText(key));
                }
            }
        }

        // Issue #1162: fire UPDATE triggers around the AST-path update with OLD/NEW row images.
        List<(Dictionary<string, object> OldRow, Dictionary<string, object> NewRow)>? triggerRows = null;
        if (ShouldFireTriggers(tableName, TriggerEvent.Update))
        {
            triggerRows = new List<(Dictionary<string, object>, Dictionary<string, object>)>();
            foreach (var oldRow in table.Select(null, null, true, false).Where(Matches()))
            {
                var newRow = BuildTriggerUpdatedRow(oldRow, updates, computed);
                triggerRows.Add((oldRow, newRow));
                FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Update, newRow: newRow, oldRow: oldRow);
            }
        }

        var affected = table.UpdateAffectedCount(Matches(), updates, computed);

        if (triggerRows is not null)
        {
            foreach (var (oldRow, newRow) in triggerRows)
            {
                FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Update, newRow: newRow, oldRow: oldRow);
            }
        }

        LastChanges = affected;
        _totalChanges += affected;

        if (returningColumns is not null && matchedRows is not null)
        {
            var rowsByKey = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            if (keyColumn is not null)
            {
                foreach (var row in table.Select(null, null, true, false))
                {
                    if (row.TryGetValue(keyColumn, out var key))
                    {
                        rowsByKey[KeyText(key)] = row;
                    }
                }
            }

            var updatedRows = new List<Dictionary<string, object>>(matchedRows.Count);
            for (int i = 0; i < matchedRows.Count; i++)
            {
                if (keyColumn is not null && newKeys is not null &&
                    rowsByKey.TryGetValue(newKeys[i], out var stored))
                {
                    updatedRows.Add(stored);
                    continue;
                }

                // A table without a primary key has no key to re-read the row by; project the update directly from
                // the matched pre-update row (the values were already computed for the table write).
                var row = matchedRows[i];
                var updated = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                foreach (var (column, value) in updates)
                {
                    updated[column] = value;
                }

                foreach (var (column, compute) in computed)
                {
                    updated[column] = compute(row)!;
                }

                updatedRows.Add(updated);
            }

            _pendingQueryResults = ProjectReturningRows(updatedRows, returningColumns);
        }

        wal?.Log(sql);
    }

    private static string KeyText(object? key) =>
        key is null or DBNull ? "NULL" : Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// Executes a DELETE whose WHERE holds a subquery: the WHERE is the AST evaluator's row predicate, and every match is
    /// found before the first row is removed, so a subquery over the same table reads it as it was.
    /// </summary>
    /// <param name="sql">The statement without its RETURNING clause.</param>
    /// <param name="tableName">The table the statement names.</param>
    /// <param name="table">The table.</param>
    /// <param name="executor">
    /// The executor of a WITH clause that precedes the DELETE, when there is one (its CTEs are in scope for the WHERE
    /// subqueries); otherwise a new one is made.
    /// </param>
    /// <returns>The deleted rows.</returns>
    private List<Dictionary<string, object>> DeleteThroughAst(
        string sql, string tableName, ITable table, AstExecutor? executor = null, int? rowLimit = null)
    {
        if (ParseStrictWithEnhancedParser(sql) is not DeleteNode node)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected a DELETE: {sql}", sql);
        }

        executor ??= new AstExecutor(this.tables, noEncrypt: false)
        {
            ReadsHiddenColumns = _readsHiddenColumns,
            ReadOncePerStatement = true,
            ColumnCollation = ColumnCollationReader(table),
        };
        var where = node.Where;
        Func<Dictionary<string, object>, bool> predicate = row => executor.MatchesWhere(where, row, tableName);
        if (rowLimit is { } limit)
        {
            // Issue #941: DELETE TOP (n) whose WHERE holds a subquery — the rows the AST matches are counted, so the
            // table removes at most n of them.
            predicate = LimitPredicate(predicate, limit);
        }

        // Issue #1162: fire DELETE triggers around the AST-path delete with the rows it is about to remove.
        List<Dictionary<string, object>>? triggerOldRows = null;
        if (ShouldFireTriggers(tableName, TriggerEvent.Delete))
        {
            triggerOldRows = table.Select(null, null, true, false)
                .Where(row => executor.MatchesWhere(where, row, tableName))
                .ToList();
            if (rowLimit is { } triggerLimit && triggerOldRows.Count > triggerLimit)
            {
                triggerOldRows = triggerOldRows.GetRange(0, Math.Max(0, triggerLimit));
            }

            foreach (var oldRow in triggerOldRows)
            {
                FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Delete, oldRow: oldRow);
            }
        }

        var deleted = table.DeleteAffectedRows(predicate);
        if (triggerOldRows is not null)
        {
            foreach (var oldRow in triggerOldRows)
            {
                FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Delete, oldRow: oldRow);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Wraps <paramref name="predicate"/> so it matches at most <paramref name="rowLimit"/> rows: the AST routes (a
    /// subquery in WHERE or SET) apply a T-SQL <c>TOP (n)</c> by counting the rows they match, because the table walks
    /// its rows once per statement. Issue #941.
    /// </summary>
    private static Func<Dictionary<string, object>, bool> LimitPredicate(
        Func<Dictionary<string, object>, bool> predicate, int rowLimit)
    {
        int matched = 0;
        return row => matched < rowLimit && predicate(row) && ++matched > 0;
    }
}
