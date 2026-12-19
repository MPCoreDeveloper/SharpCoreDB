// <copyright file="SqlParser.DML.InsertConflict.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System.Text.RegularExpressions;

/// <summary>
/// INSERT conflict policy helpers: INSERT OR … / ON CONFLICT DO NOTHING / ON CONFLICT DO UPDATE SET.
/// </summary>
public partial class SqlParser
{
    private bool ShouldSkipInsertForConflictPolicy(
        string tableName,
        ITable table,
        Dictionary<string, object> row,
        InsertConflictPolicy conflictPolicy,
        InsertOnConflictAction onConflictAction,
        List<string> conflictTargetColumns,
        Dictionary<string, string>? doUpdateAssignments = null,
        string? doUpdateWhere = null)
    {
        bool isDoNothing = onConflictAction is InsertOnConflictAction.DoNothing;
        bool isDoUpdate  = onConflictAction is InsertOnConflictAction.DoUpdate;

        if (conflictPolicy is InsertConflictPolicy.None && !isDoNothing && !isDoUpdate)
            return false;

        if (!TryDetectInsertConflict(table, row, conflictTargetColumns,
                out var conflictingPrimaryKey, out var conflictMessage))
            return false;

        if (isDoNothing)
            return true;

        if (isDoUpdate && conflictingPrimaryKey is not null && doUpdateAssignments is not null)
        {
            HandleDoUpdateConflict(tableName, table, conflictingPrimaryKey, row,
                doUpdateAssignments, doUpdateWhere);
            return true;
        }

        return conflictPolicy switch
        {
            InsertConflictPolicy.Ignore  => true,
            InsertConflictPolicy.Replace => conflictingPrimaryKey is not null
                ? !HandleReplaceConflict(tableName, conflictingPrimaryKey)
                : throw new InvalidOperationException(conflictMessage),
            InsertConflictPolicy.Fail    => throw new InvalidOperationException(conflictMessage),
            InsertConflictPolicy.Abort   => throw new InvalidOperationException(conflictMessage),
            _                            => false,
        };
    }

    private static bool TryDetectInsertConflict(
        ITable table,
        Dictionary<string, object> row,
        List<string> conflictTargetColumns,
        out object? conflictingPrimaryKey,
        out string conflictMessage)
    {
        conflictingPrimaryKey = null;
        conflictMessage = string.Empty;

        bool restrictToTarget = conflictTargetColumns.Count > 0;

        if (table.PrimaryKeyIndex >= 0)
        {
            var pkColumn = table.Columns[table.PrimaryKeyIndex];
            bool pkTargeted = !restrictToTarget ||
                conflictTargetColumns.Contains(pkColumn, StringComparer.OrdinalIgnoreCase);

            if (pkTargeted &&
                row.TryGetValue(pkColumn, out var pkValue) &&
                pkValue is not null and not DBNull)
            {
                if (table.FindByPrimaryKey(pkValue) is not null)
                {
                    conflictingPrimaryKey = pkValue;
                    conflictMessage = $"Duplicate key value '{pkValue}' violates primary key constraint on '{pkColumn}'";
                    return true;
                }
            }
        }

        if (table is Table concreteTable &&
            concreteTable.TryGetConflictingUniquePrimaryKey(row, conflictTargetColumns,
                out conflictingPrimaryKey) &&
            conflictingPrimaryKey is not null)
        {
            conflictMessage = "Duplicate key value violates a UNIQUE constraint";
            return true;
        }

        return false;
    }

    private void RollbackInsertedRows(string tableName, List<object> insertedPrimaryKeys)
    {
        if (insertedPrimaryKeys.Count == 0)
            return;

        if (!this.tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException(
                $"Table {tableName} does not exist for statement rollback");

        for (int i = insertedPrimaryKeys.Count - 1; i >= 0; i--)
        {
            if (!table.DeleteByPrimaryKey(insertedPrimaryKeys[i]))
                throw new InvalidOperationException(
                    $"Failed to roll back inserted row with primary key '{insertedPrimaryKeys[i]}' after INSERT OR ABORT conflict");
        }
    }

    private bool HandleReplaceConflict(string tableName, object pkValue)
    {
        if (!this.tables.TryGetValue(tableName, out var table))
            return false;

        return table.DeleteByPrimaryKey(pkValue);
    }

    /// <summary>
    /// Applies DO UPDATE SET assignments to the conflicting row.
    /// Supports excluded.col references (incoming values), bare column names (existing values), and literals.
    /// Optionally skips the update when doUpdateWhere evaluates to false.
    /// </summary>
    private static void HandleDoUpdateConflict(
        string tableName,
        ITable table,
        object conflictingPrimaryKey,
        Dictionary<string, object> incomingRow,
        Dictionary<string, string> assignments,
        string? whereExpression)
    {
        var existingRow = table.FindByPrimaryKey(conflictingPrimaryKey);
        if (existingRow is null)
            return;

        if (!string.IsNullOrWhiteSpace(whereExpression) &&
            !EvaluateDoUpdateWhere(whereExpression, existingRow, incomingRow, table))
        {
            return;
        }

        var updates = new Dictionary<string, object>();
        foreach (var (colName, exprStr) in assignments)
        {
            var colIdx = table.Columns.IndexOf(colName);
            if (colIdx < 0)
                continue;

            var targetType = table.ColumnTypes[colIdx];
            var value = ResolveDoUpdateExpression(exprStr, incomingRow, existingRow, targetType);
            if (value is not null)
                updates[colName] = value;
        }

        if (updates.Count > 0 && table is Table concreteTable)
            concreteTable.UpdateByPrimaryKey(conflictingPrimaryKey, updates);
    }

    /// <summary>
    /// Resolves a DO UPDATE SET expression string to a concrete value.
    /// Priority: excluded.col → bare existing column → literal.
    /// </summary>
    private static object? ResolveDoUpdateExpression(
        string expr,
        Dictionary<string, object> incomingRow,
        Dictionary<string, object> existingRow,
        DataType targetType)
    {
        expr = expr.Trim();

        if (expr.StartsWith("excluded.", StringComparison.OrdinalIgnoreCase))
        {
            var col = expr["excluded.".Length..].Trim();
            return incomingRow.TryGetValue(col, out var v) ? v : null;
        }

        if (existingRow.TryGetValue(expr, out var existingVal))
            return existingVal;

        return SqlParser.ParseValue(expr, targetType);
    }

    /// <summary>
    /// Evaluates the DO UPDATE WHERE expression against the existing and incoming rows.
    /// Supports IS NULL / IS NOT NULL, col op excluded.col, and col op literal.
    /// </summary>
    private static bool EvaluateDoUpdateWhere(
        string whereExpr,
        Dictionary<string, object> existingRow,
        Dictionary<string, object> incomingRow,
        ITable table)
    {
        whereExpr = whereExpr.Trim();

        var isNotNullMatch = Regex.Match(whereExpr, @"^(\w+)\s+IS\s+NOT\s+NULL$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (isNotNullMatch.Success)
        {
            var col = isNotNullMatch.Groups[1].Value;
            return existingRow.TryGetValue(col, out var v) && v is not null and not DBNull;
        }

        var isNullMatch = Regex.Match(whereExpr, @"^(\w+)\s+IS\s+NULL$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (isNullMatch.Success)
        {
            var col = isNullMatch.Groups[1].Value;
            return !existingRow.TryGetValue(col, out var v) || v is null or DBNull;
        }

        var excludedOpMatch = Regex.Match(
            whereExpr, @"^(\w+)\s*([<>=!]+)\s*excluded\.(\w+)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (excludedOpMatch.Success)
        {
            var leftCol  = excludedOpMatch.Groups[1].Value;
            var op       = excludedOpMatch.Groups[2].Value;
            var rightCol = excludedOpMatch.Groups[3].Value;
            existingRow.TryGetValue(leftCol,  out var leftVal);
            incomingRow.TryGetValue(rightCol, out var rightVal);
            return SqlParser.AreValuesEqual(leftVal, rightVal)
                ? op is "=" or "==" or ">=" or "<="
                : ConflictCompareValues(leftVal, rightVal, op);
        }

        var literalOpMatch = Regex.Match(whereExpr, @"^(\w+)\s*([<>=!]+)\s*(.+)$", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (literalOpMatch.Success)
        {
            var leftCol  = literalOpMatch.Groups[1].Value;
            var op       = literalOpMatch.Groups[2].Value;
            // Keep the raw literal: ParseValue removes one pair of quotes and collapses doubling. Trimming quotes
            // here as well stripped a value that legitimately ends in a quote (known issue 7's shape).
            var rightRaw = literalOpMatch.Groups[3].Value.Trim();
            existingRow.TryGetValue(leftCol, out var leftVal);
            var colIdx   = table.Columns.IndexOf(leftCol);
            var colType  = colIdx >= 0 ? table.ColumnTypes[colIdx] : DataType.String;
            var rightVal = SqlParser.ParseValue(rightRaw, colType);
            return SqlParser.AreValuesEqual(leftVal, rightVal)
                ? op is "=" or "==" or ">=" or "<="
                : ConflictCompareValues(leftVal, rightVal, op);
        }

        return true;
    }

    private static bool ConflictCompareValues(object? left, object? right, string op)
    {
        if (left is null || right is null)
            return false;

        int cmp;
        try   { cmp = Comparer<object>.Default.Compare(left, right); }
        catch { cmp = string.Compare(left.ToString(), right.ToString(), StringComparison.Ordinal); }

        return op switch
        {
            "<"          => cmp < 0,
            "<="         => cmp <= 0,
            ">"          => cmp > 0,
            ">="         => cmp >= 0,
            "!=" or "<>" => cmp != 0,
            _            => false,
        };
    }

    /// <summary>
    /// Matches SQLite's INSERT conflict clause at the start of a statement — <c>INSERT OR
    /// REPLACE|IGNORE|ABORT|FAIL|ROLLBACK INTO …</c> or the <c>REPLACE INTO …</c> alias — and returns the statement
    /// rewritten as <c>INSERT OR &lt;verb&gt; INTO …</c> with its conflict policy. A plain <c>INSERT INTO</c> is not
    /// matched.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="parts">The statement's tokenized parts.</param>
    /// <param name="normalizedSql">The statement to run (the alias rewritten; otherwise <paramref name="sql"/>).</param>
    /// <param name="conflictPolicy">The clause's conflict verb.</param>
    /// <returns><see langword="true"/> when the statement carries a conflict clause.</returns>
    private static bool TryReadInsertConflictPolicy(
        string sql, string[] parts, out string normalizedSql, out InsertConflictPolicy conflictPolicy)
    {
        normalizedSql = sql;
        conflictPolicy = InsertConflictPolicy.None;
        if (parts.Length == 0)
        {
            return false;
        }

        var first = parts[0].TrimEnd(';');
        if (first.Equals(SqlConstants.INSERT, StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length < 3 || !parts[1].Equals("OR", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            conflictPolicy = parts[2].TrimEnd(';').ToUpperInvariant() switch
            {
                "REPLACE" => InsertConflictPolicy.Replace,
                "IGNORE" => InsertConflictPolicy.Ignore,
                "ABORT" => InsertConflictPolicy.Abort,
                "FAIL" => InsertConflictPolicy.Fail,
                // ROLLBACK aborts the statement and rolls the transaction back; a refused insert throws out of the
                // statement here, so the statement-level effect is ABORT's.
                "ROLLBACK" => InsertConflictPolicy.Abort,
                _ => InsertConflictPolicy.None,
            };

            return conflictPolicy is not InsertConflictPolicy.None;
        }

        if (first.Equals("REPLACE", StringComparison.OrdinalIgnoreCase) &&
            parts.Length > 1 && parts[1].Equals(SqlConstants.INTO, StringComparison.OrdinalIgnoreCase))
        {
            // REPLACE INTO is SQLite's alias for INSERT OR REPLACE INTO: rewritten so the insert path reads one shape.
            int keywordStart = sql.Length - sql.AsSpan().TrimStart().Length;
            normalizedSql = "INSERT OR REPLACE" + sql[(keywordStart + "REPLACE".Length)..];
            conflictPolicy = InsertConflictPolicy.Replace;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Applies SQLite's INSERT conflict clause to one row about to be inserted: <c>OR REPLACE</c> deletes every row
    /// the new row conflicts with (the same primary key, or a UNIQUE column, index or constraint) before the insert,
    /// and <c>OR IGNORE</c> reports the row as skipped when it conflicts. The ABORT, FAIL and ROLLBACK verbs leave the
    /// insert to the table, which refuses the conflict.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="conflictPolicy">The clause's conflict verb, or <see cref="InsertConflictPolicy.None"/>.</param>
    /// <returns><see langword="true"/> when the row must be skipped (OR IGNORE on a conflict).</returns>
    private static bool ApplyInsertConflictPolicy(ITable table, Dictionary<string, object> row, InsertConflictPolicy conflictPolicy)
    {
        if (conflictPolicy is not (InsertConflictPolicy.Replace or InsertConflictPolicy.Ignore))
        {
            return false;
        }

        if (table is SingleFileTable singleFile)
        {
            if (conflictPolicy is InsertConflictPolicy.Ignore)
            {
                return singleFile.InsertWouldConflict(row);
            }

            singleFile.DeleteRowsConflictingWithInsert(row);
            return false;
        }

        if (table is Table concreteTable)
        {
            if (conflictPolicy is InsertConflictPolicy.Ignore)
            {
                return FindConflictingPrimaryKey(concreteTable, row) is not null ||
                    (concreteTable.TryGetConflictingUniquePrimaryKey(row, conflictTargetColumns: null, out var conflictPk) &&
                     conflictPk is not null);
            }

            // OR REPLACE: the new row can conflict with several rows (two UNIQUE columns held by different rows, or
            // the primary key and a UNIQUE value) — delete one conflicting row and look again until none is left.
            for (int attempt = 0; attempt < 64; attempt++)
            {
                if (FindConflictingPrimaryKey(concreteTable, row) is { } sameKey)
                {
                    concreteTable.DeleteByPrimaryKey(sameKey);
                    continue;
                }

                if (concreteTable.TryGetConflictingUniquePrimaryKey(row, conflictTargetColumns: null, out var uniqueConflictingPk) &&
                    uniqueConflictingPk is not null)
                {
                    concreteTable.DeleteByPrimaryKey(uniqueConflictingPk);
                    continue;
                }

                break;
            }

            return false;
        }

        // Any other ITable implementation: the primary key is the only conflict this path can resolve.
        if (FindConflictingPrimaryKey(table, row) is not { } pk)
        {
            return false;
        }

        return conflictPolicy is InsertConflictPolicy.Ignore || !table.DeleteByPrimaryKey(pk);
    }

    /// <summary>
    /// The primary key value of an existing row <paramref name="row"/> collides with, or <see langword="null"/> when
    /// there is none: a row without a key value (a generated key cannot collide) and a NULL never conflict.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="row">The row about to be inserted.</param>
    /// <returns>The conflicting key value, or <see langword="null"/>.</returns>
    private static object? FindConflictingPrimaryKey(ITable table, Dictionary<string, object> row)
    {
        if (table.PrimaryKeyIndex < 0 || table.PrimaryKeyIndex >= table.Columns.Count)
        {
            return null;
        }

        var pkColumn = table.Columns[table.PrimaryKeyIndex];
        if (!row.TryGetValue(pkColumn, out var pkValue) || pkValue is null or DBNull)
        {
            return null;
        }

        return table.FindByPrimaryKey(pkValue) is null ? null : pkValue;
    }
}
