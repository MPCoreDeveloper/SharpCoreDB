// <copyright file="SqlParser.DML.Subqueries.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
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
    private void ExecuteUpdateThroughAst(string sql, string tableName, ITable table, IWAL? wal, AstExecutor? executor = null)
    {
        if (ParseStrictWithEnhancedParser(sql) is not UpdateNode node)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected an UPDATE: {sql}", sql);
        }

        executor ??= new AstExecutor(this.tables, noEncrypt: false) { ReadsHiddenColumns = _readsHiddenColumns, ReadOncePerStatement = true };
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
            if (expression is LiteralNode literal)
            {
                updates[column] = ConvertParameterValue(literal.Value, type);
            }
            else
            {
                computed.Add(new(column, row => ConvertParameterValue(executor.EvaluateRowValue(expression, row, tableName), type)));
            }
        }

        var where = node.Where;
        var affected = table.UpdateAffectedCount(
            row => executor.MatchesWhere(where, row, tableName), updates, computed);

        _lastChanges = affected;
        _totalChanges += affected;
        wal?.Log(sql);
    }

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
    private List<Dictionary<string, object>> DeleteThroughAst(string sql, string tableName, ITable table, AstExecutor? executor = null)
    {
        if (ParseStrictWithEnhancedParser(sql) is not DeleteNode node)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected a DELETE: {sql}", sql);
        }

        executor ??= new AstExecutor(this.tables, noEncrypt: false) { ReadsHiddenColumns = _readsHiddenColumns, ReadOncePerStatement = true };
        var where = node.Where;
        return table.DeleteAffectedRows(row => executor.MatchesWhere(where, row, tableName));
    }
}
