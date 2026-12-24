// <copyright file="SqlParser.DML.InsertConflict.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// INSERT conflict policy helpers: INSERT OR … / ON CONFLICT DO NOTHING / ON CONFLICT DO UPDATE SET.
/// </summary>
public partial class SqlParser
{
    /// <summary>The outcome of applying an INSERT's conflict policy to one row.</summary>
    /// <param name="SkipInsert">Whether the row must not be inserted (skipped or updated in place).</param>
    /// <param name="UpdatedRow">The stored row after <c>DO UPDATE</c>, or <see langword="null"/> when nothing was updated.</param>
    private readonly record struct InsertConflictResult(bool SkipInsert, Dictionary<string, object>? UpdatedRow);

    private InsertConflictResult ShouldSkipInsertForConflictPolicy(
        string tableName,
        ITable table,
        Dictionary<string, object> row,
        InsertConflictPolicy conflictPolicy,
        InsertOnConflictClause? onConflict)
    {
        bool isDoNothing = onConflict?.Action is InsertOnConflictAction.DoNothing;
        bool isDoUpdate  = onConflict?.Action is InsertOnConflictAction.DoUpdate;

        if (conflictPolicy is InsertConflictPolicy.None && !isDoNothing && !isDoUpdate)
            return new InsertConflictResult(false, null);

        if (!TryDetectInsertConflict(table, row, onConflict?.TargetColumns ?? [],
                out var conflictingPrimaryKey, out var conflictMessage))
            return new InsertConflictResult(false, null);

        if (isDoNothing)
            return new InsertConflictResult(true, null);

        if (onConflict is { Action: InsertOnConflictAction.DoUpdate } && conflictingPrimaryKey is not null)
        {
            var updatedRow = HandleDoUpdateConflict(tableName, table, conflictingPrimaryKey, row,
                onConflict.Assignments, onConflict.Where);
            return new InsertConflictResult(true, updatedRow);
        }

        return conflictPolicy switch
        {
            InsertConflictPolicy.Ignore  => new InsertConflictResult(true, null),
            InsertConflictPolicy.Replace => conflictingPrimaryKey is not null
                ? new InsertConflictResult(!HandleReplaceConflict(tableName, conflictingPrimaryKey), null)
                : throw new InvalidOperationException(conflictMessage),
            InsertConflictPolicy.Fail    => throw new InvalidOperationException(conflictMessage),
            InsertConflictPolicy.Abort   => throw new InvalidOperationException(conflictMessage),
            _                            => new InsertConflictResult(false, null),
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

        if (table is SingleFileTable singleFile)
        {
            // Single-file storage has no index objects; its unique-key sets and modelled primary-key tuple answer the
            // conflict (the primary-key column above already covered the key-typed form).
            if (singleFile.FindConflictingPrimaryKeyKey(row, conflictTargetColumns) is { } singleFileKey)
            {
                conflictingPrimaryKey = singleFileKey;
                conflictMessage = "Duplicate key value violates a UNIQUE constraint";
                return true;
            }

            return false;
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
    /// Supports excluded.col references (incoming values), bare/qualified column names (existing values), literals and
    /// scalar expressions. Optionally skips the update when doUpdateWhere evaluates to false.
    /// </summary>
    /// <returns>The stored row after the update, or <see langword="null"/> when the update was skipped.</returns>
    private static Dictionary<string, object>? HandleDoUpdateConflict(
        string tableName,
        ITable table,
        object conflictingPrimaryKey,
        Dictionary<string, object> incomingRow,
        Dictionary<string, string> assignments,
        string? whereExpression)
    {
        var existingRow = table.FindByPrimaryKey(conflictingPrimaryKey);
        if (existingRow is null)
            return null;

        if (DoUpdateValues(tableName, table, existingRow, incomingRow, assignments, whereExpression) is not { } updates)
        {
            return null;
        }

        if (updates.Count > 0 && !table.UpdateByPrimaryKey(conflictingPrimaryKey, updates))
            return null;

        // A DO UPDATE may move the row to another primary key (ON CONFLICT ... DO UPDATE SET id = ...).
        // Look it up under the key it was written to, not the key it used to have; the old key now returns null
        // and the previous fallback handed RETURNING the pre-update row.
        object lookupKey = conflictingPrimaryKey;
        if (table.PrimaryKeyIndex >= 0 && table.PrimaryKeyIndex < table.Columns.Count)
        {
            string primaryKeyColumn = table.Columns[table.PrimaryKeyIndex];
            foreach (var (column, value) in updates)
            {
                if (column.Equals(primaryKeyColumn, StringComparison.OrdinalIgnoreCase))
                {
                    lookupKey = value ?? DBNull.Value;
                    break;
                }
            }
        }

        // ITable.FindByPrimaryKey returns the row as stored after the point update (directory and single-file).
        return table.FindByPrimaryKey(lookupKey) ?? existingRow;
    }

    /// <summary>
    /// The values a DO UPDATE SET writes to <paramref name="existingRow"/>, or <see langword="null"/> when its WHERE
    /// leaves the row alone.
    /// </summary>
    private static Dictionary<string, object>? DoUpdateValues(
        string tableName,
        ITable table,
        Dictionary<string, object> existingRow,
        Dictionary<string, object> incomingRow,
        Dictionary<string, string> assignments,
        string? whereExpression)
    {
        incomingRow = WithColumnDefaults(table, incomingRow);

        if (!string.IsNullOrWhiteSpace(whereExpression) &&
            !EvaluateDoUpdateWhere(whereExpression, existingRow, incomingRow, table, tableName))
        {
            return null;
        }

        var updates = new Dictionary<string, object>();
        foreach (var (colName, exprStr) in assignments)
        {
            var colIdx = table.Columns.IndexOf(colName);
            if (colIdx < 0)
                continue;

            // `DO UPDATE SET id = DEFAULT` takes what an INSERT leaving the column out would store (SqlSetDefault).
            var value = SqlSetDefault.IsDefaultKeyword(exprStr) && SqlSetDefault.Applies(table, colIdx)
                ? SqlSetDefault.Resolve(table, colIdx)
                : ResolveDoUpdateExpression(exprStr, tableName, incomingRow, existingRow, table.ColumnTypes[colIdx]);
            if (value is not null)
                updates[colName] = value;
        }

        return updates;
    }

    /// <summary>
    /// The row the INSERT would have stored, for <c>excluded</c>: a column the statement leaves out takes its DEFAULT
    /// (or NULL), as SQLite fills it in before the conflict is found. <c>excluded.qty</c> of
    /// <c>INSERT INTO u (id, name) …</c> read NULL where the column's default was due.
    /// </summary>
    private static Dictionary<string, object> WithColumnDefaults(ITable table, Dictionary<string, object> incomingRow)
    {
        Dictionary<string, object>? filled = null;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            if (incomingRow.ContainsKey(column) || incomingRow.Keys.Any(key => key.Equals(column, StringComparison.OrdinalIgnoreCase)))
                continue;

            filled ??= new Dictionary<string, object>(incomingRow, StringComparer.OrdinalIgnoreCase);
            filled[column] = i < table.DefaultValues.Count && table.DefaultValues[i] is { } value ? value : DBNull.Value;
        }

        return filled ?? incomingRow;
    }

    /// <summary>
    /// Resolves a DO UPDATE SET expression string to a concrete value: a scalar expression over the existing row,
    /// <c>excluded.col</c> (incoming values) and the table-qualified existing row, with literals and bare columns as
    /// special cases.
    /// </summary>
    private static object? ResolveDoUpdateExpression(
        string expr,
        string tableName,
        Dictionary<string, object> incomingRow,
        Dictionary<string, object> existingRow,
        DataType targetType)
    {
        expr = expr.Trim();

        if (expr.StartsWith("excluded.", StringComparison.OrdinalIgnoreCase) &&
            IsSimpleExcludedReference(expr, out var excludedColumn))
        {
            return incomingRow.TryGetValue(excludedColumn, out var value)
                ? CoerceDoUpdateValue(value, targetType)
                : DBNull.Value;
        }

        var evalRow = BuildDoUpdateEvaluationRow(tableName, existingRow, incomingRow);
        if (SqlScalarExpression.TryParse(expr, out var node))
        {
            return CoerceDoUpdateValue(SqlScalarExpression.Evaluate(node, evalRow), targetType);
        }

        if (existingRow.TryGetValue(expr, out var existingVal))
            return CoerceDoUpdateValue(existingVal, targetType);

        return SqlParser.ParseValue(expr, targetType);
    }

    /// <summary>Whether <paramref name="expr"/> is exactly <c>excluded.&lt;identifier&gt;</c>.</summary>
    private static bool IsSimpleExcludedReference(string expr, out string column)
    {
        column = expr["excluded.".Length..].Trim();
        return column.Length > 0 &&
            column.All(static c => char.IsLetterOrDigit(c) || c == '_' || c == '$');
    }

    /// <summary>Builds the evaluation row for DO UPDATE SET and WHERE: existing, table-qualified and excluded columns.</summary>
    private static Dictionary<string, object> BuildDoUpdateEvaluationRow(
        string tableName,
        Dictionary<string, object> existingRow,
        Dictionary<string, object> incomingRow)
    {
        var evalRow = new Dictionary<string, object>(
            existingRow.Count * 2 + incomingRow.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in existingRow)
        {
            evalRow[key] = value;
            if (!string.IsNullOrEmpty(tableName))
            {
                evalRow[$"{tableName}.{key}"] = value;
            }
        }

        foreach (var (key, value) in incomingRow)
        {
            evalRow[$"excluded.{key}"] = value;
        }

        return evalRow;
    }

    /// <summary>Coerces a computed DO UPDATE value to the target column's type.</summary>
    private static object? CoerceDoUpdateValue(object? value, DataType targetType)
    {
        if (value is null or DBNull)
            return DBNull.Value;

        if ((value is DateTime && targetType is DataType.DateTime) ||
            (value is bool && targetType is DataType.Boolean) ||
            (value is string && targetType is DataType.String))
        {
            return value;
        }

        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        return SqlParser.ParseValue(text, targetType);
    }

    /// <summary>
    /// Evaluates the DO UPDATE WHERE expression against the existing and incoming rows.
    /// Supports computed conditions, IS NULL / IS NOT NULL, col op excluded.col, and col op literal.
    /// </summary>
    private static bool EvaluateDoUpdateWhere(
        string whereExpr,
        Dictionary<string, object> existingRow,
        Dictionary<string, object> incomingRow,
        ITable table,
        string tableName)
    {
        whereExpr = whereExpr.Trim();

        var evalRow = BuildDoUpdateEvaluationRow(tableName, existingRow, incomingRow);
        if (SqlScalarExpression.TryEvaluateCondition(evalRow, whereExpr, out var evaluated))
            return evaluated;

        // A plain comparison over qualified names (excluded.qty > 100, t.qty < excluded.qty) is no computed condition,
        // and the readers below take only bare names: it fell through to "update" and the WHERE was ignored.
        if (SqlScalarExpression.TryEvaluateAnyCondition(evalRow, whereExpr, out var compared))
            return compared;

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
    /// The per-row conflict handling of an INSERT: a trailing SQLite <c>ON CONFLICT</c> clause first (DO NOTHING /
    /// DO UPDATE — the upsert the parser read but no execution path applied), else the <c>INSERT OR …</c> verb.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="table">The table.</param>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="conflictPolicy">The statement's <c>INSERT OR …</c> verb, or <see cref="InsertConflictPolicy.None"/>.</param>
    /// <param name="onConflict">The parsed <c>ON CONFLICT</c> clause, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the row must not be inserted (skipped, or the existing row updated).</returns>
    private bool ApplyInsertConflictPolicies(
        string tableName,
        ITable table,
        Dictionary<string, object> row,
        InsertConflictPolicy conflictPolicy,
        InsertOnConflictClause? onConflict,
        out Dictionary<string, object>? updatedRow)
    {
        updatedRow = null;
        if (onConflict is not null)
        {
            var result = ShouldSkipInsertForConflictPolicy(
                tableName, table, row, conflictPolicy, onConflict);
            updatedRow = result.UpdatedRow;
            return result.SkipInsert;
        }

        return ApplyInsertConflictPolicy(table, row, conflictPolicy);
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

    /// <summary>
    /// The trailing <c>ON CONFLICT [(columns)] DO NOTHING | DO UPDATE SET … [WHERE …]</c> clause of an INSERT, as
    /// SQLite reads it. <see cref="TargetColumns"/> is empty for a bare <c>ON CONFLICT</c>.
    /// </summary>
    /// <param name="Action">DO NOTHING or DO UPDATE.</param>
    /// <param name="TargetColumns">The conflict target columns, or an empty list for every conflict.</param>
    /// <param name="Assignments">The DO UPDATE SET assignments, column → expression text (excluded.col, a column, a literal).</param>
    /// <param name="Where">The optional DO UPDATE WHERE expression.</param>
    private sealed record InsertOnConflictClause(
        InsertOnConflictAction Action,
        List<string> TargetColumns,
        Dictionary<string, string> Assignments,
        string? Where);

    /// <summary>
    /// Reads a trailing <c>ON CONFLICT …</c> clause from an INSERT and returns the statement without it, or the
    /// statement unchanged when it carries none. The clause is the SQLite upsert syntax the AST parser already
    /// understood (<c>InsertNode.OnConflictAction</c>) but no execution path honoured: the insert raised its key
    /// violation. <see cref="ShouldSkipInsertForConflictPolicy"/> applies it per row.
    /// </summary>
    /// <param name="sql">The INSERT statement (without a RETURNING clause).</param>
    /// <param name="withoutClause">The statement with the clause removed (values/source parsing reads it clean).</param>
    /// <returns>The clause, or <see langword="null"/> when there is none or it cannot be read.</returns>
    private static InsertOnConflictClause? TryReadInsertOnConflictClause(string sql, out string withoutClause)
    {
        withoutClause = sql;
        int at = FindTopLevelOnConflict(sql);
        if (at < 0)
        {
            return null;
        }

        int i = SkipSpaces(sql, at + 2);
        if (!StartsWithWord(sql, i, "CONFLICT"))
        {
            return null;
        }

        i += "CONFLICT".Length;
        var targets = new List<string>();
        i = SkipSpaces(sql, i);
        if (i < sql.Length && sql[i] == '(')
        {
            int close = FindClosingParen(sql, i);
            if (close < 0)
            {
                return null;
            }

            foreach (var piece in SplitTopLevel(sql[(i + 1)..close], ','))
            {
                var column = piece.Trim().Trim('"', '`', '[', ']');
                if (column.Length > 0)
                {
                    targets.Add(column);
                }
            }

            i = close + 1;
        }

        i = SkipSpaces(sql, i);
        if (!StartsWithWord(sql, i, "DO"))
        {
            return null;
        }

        i = SkipSpaces(sql, i + 2);
        InsertOnConflictClause? clause;
        if (StartsWithWord(sql, i, "NOTHING"))
        {
            i += "NOTHING".Length;
            clause = new InsertOnConflictClause(InsertOnConflictAction.DoNothing, targets, [], null);
        }
        else if (StartsWithWord(sql, i, "UPDATE"))
        {
            i = SkipSpaces(sql, i + "UPDATE".Length);
            if (!StartsWithWord(sql, i, "SET"))
            {
                return null;
            }

            i = SkipSpaces(sql, i + 3);
            int setEnd = FindTopLevelKeyword(sql, i, "WHERE", "RETURNING");
            if (setEnd < 0)
            {
                setEnd = sql.Length;
            }

            var assignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var piece in SplitTopLevel(sql[i..setEnd], ','))
            {
                int eq = FindTopLevelChar(piece, '=');
                if (eq <= 0)
                {
                    continue;
                }

                var column = piece[..eq].Trim().Trim('"', '`', '[', ']');
                var expression = piece[(eq + 1)..].Trim();
                if (column.Length > 0 && expression.Length > 0)
                {
                    assignments[column] = expression;
                }
            }

            string? where = null;
            int whereAt = setEnd;
            if (whereAt < sql.Length)
            {
                whereAt = SkipSpaces(sql, whereAt);
                if (StartsWithWord(sql, whereAt, "WHERE"))
                {
                    int whereStart = whereAt + "WHERE".Length;
                    int whereEnd = FindTopLevelKeyword(sql, whereStart, "RETURNING");
                    if (whereEnd < 0)
                    {
                        whereEnd = sql.Length;
                    }

                    var text = sql[whereStart..whereEnd].Trim().TrimEnd(';').Trim();
                    where = text.Length == 0 ? null : text;
                    whereAt = whereEnd;
                }
            }

            clause = new InsertOnConflictClause(InsertOnConflictAction.DoUpdate, targets, assignments, where);
            i = whereAt;
        }
        else
        {
            return null;
        }

        // The statement ends after the clause (a RETURNING was already cut off by the caller; a ';' may follow).
        int clauseEnd = i;
        while (clauseEnd < sql.Length && (char.IsWhiteSpace(sql[clauseEnd]) || sql[clauseEnd] == ';'))
        {
            clauseEnd++;
        }

        withoutClause = (sql[..at].TrimEnd() + " " + sql[clauseEnd..]).TrimEnd();
        return clause;
    }

    /// <summary>The index of a top-level <c>ON</c> immediately followed by <c>CONFLICT</c>, or -1.</summary>
    private static int FindTopLevelOnConflict(string sql)
    {
        int depth = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(sql, i);
                if (end < 0)
                {
                    return -1;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                i++;
                continue;
            }

            if (depth == 0 && StartsWithWord(sql, i, "ON") &&
                (i == 0 || !(char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_')))
            {
                int next = SkipSpaces(sql, i + 2);
                if (StartsWithWord(sql, next, "CONFLICT"))
                {
                    return i;
                }
            }

            i++;
        }

        return -1;
    }

    /// <summary>Finds the <c>)</c> matching the <c>(</c> at <paramref name="open"/>, quotes honoured, or -1.</summary>
    private static int FindClosingParen(string sql, int open)
    {
        int depth = 0;
        int i = open;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(sql, i);
                if (end < 0)
                {
                    return -1;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary>The first of <paramref name="words"/> found at top level (quotes and parentheses skipped), or -1.</summary>
    private static int FindTopLevelKeyword(string sql, int start, params string[] words)
    {
        int depth = 0;
        int i = start;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(sql, i);
                if (end < 0)
                {
                    return -1;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                i++;
                continue;
            }

            if (depth != 0 || (i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_')))
            {
                i++;
                continue;
            }

            if (words.Any(word => StartsWithWord(sql, i, word)))
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Splits <paramref name="text"/> at top-level occurrences of <paramref name="separator"/>.</summary>
    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        int depth = 0;
        int start = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(text, i);
                if (end < 0)
                {
                    break;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (depth == 0 && c == separator)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }

            i++;
        }

        parts.Add(text[start..]);
        return parts;
    }

    private static int FindTopLevelChar(string text, char target)
    {
        int depth = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int end = SqlParser.QuotedEnd(text, i);
                if (end < 0)
                {
                    return -1;
                }

                i = end;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (depth == 0 && c == target)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    private static int SkipSpaces(string sql, int i)
    {
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>Whether <paramref name="word"/> starts at <paramref name="i"/> as a whole word (any case).</summary>
    private static bool StartsWithWord(string sql, int i, string word) =>
        i >= 0 && i + word.Length <= sql.Length &&
        sql.AsSpan(i, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase) &&
        (i + word.Length == sql.Length || !(char.IsLetterOrDigit(sql[i + word.Length]) || sql[i + word.Length] == '_'));
}
