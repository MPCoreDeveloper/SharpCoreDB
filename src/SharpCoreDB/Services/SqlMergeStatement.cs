// <copyright file="SqlMergeStatement.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Text;

/// <summary>
/// Executes ANSI SQL <c>MERGE INTO target USING source ON condition WHEN [NOT] MATCHED [AND condition] THEN …</c>
/// (issue #789, item D7) on both storage layouts through <see cref="IDatabase"/>.
/// <para>
/// The source is a table or a parenthesised subquery; the matching, the conditions and the action expressions
/// (<c>UPDATE SET col = expr, …</c>, <c>DELETE</c>, <c>INSERT [(cols)] VALUES (exprs)</c>) are evaluated with the shared
/// scalar evaluator over a row that carries the target columns (bare and <c>target.col</c> / alias-qualified) and the
/// source columns (bare where the target does not have the column, and alias-qualified). Every match is decided before
/// the first write, and the actions run in a transaction when none is active, so a failure leaves no partial merge.
/// </para>
/// </summary>
internal static class SqlMergeStatement
{
    private enum MergeAction
    {
        Update,
        Delete,
        Insert,
    }

    private sealed record Assignment(string Column, string Expression);

    private sealed class WhenClause
    {
        public required bool Matched { get; init; }

        public string? Condition { get; init; }

        public required MergeAction Action { get; init; }

        public List<Assignment> Set { get; init; } = [];

        public List<string> InsertColumns { get; init; } = [];

        public List<string> InsertValues { get; init; } = [];
    }

    private sealed class MergePlan
    {
        public required string Target { get; init; }

        public string? TargetAlias { get; init; }

        public required string SourceQuery { get; init; }

        /// <summary>The alias, or the source table's name, that qualifies source columns; null for an unaliased subquery.</summary>
        public string? SourceQualifier { get; init; }

        public required string OnCondition { get; init; }

        public WhenClause? WhenMatched { get; set; }

        public WhenClause? WhenNotMatched { get; set; }
    }

    private static readonly string[] KeywordsWhen = ["WHEN"];

    private static readonly string[] KeywordsThenOrWhen = ["THEN", "WHEN"];

    /// <summary>
    /// Executes <paramref name="sql"/> when it is a <c>MERGE</c> statement.
    /// </summary>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="database">The database to merge into.</param>
    /// <returns><see langword="true"/> when the statement was a MERGE statement and has been executed.</returns>
    internal static bool TryExecute(string sql, IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);

        // One span prefix check: an ordinary statement allocates nothing (the batch allocation canary fails a
        // per-statement token list).
        var span = sql.AsSpan().TrimStart();
        if (!span.StartsWith("MERGE", StringComparison.OrdinalIgnoreCase) ||
            (span.Length > 5 && IsWordChar(span[5])))
        {
            return false;
        }

        var statement = sql.Trim().TrimEnd(';').TrimEnd();
        Execute(Parse(statement), database, statement);
        return true;
    }

    private static MergePlan Parse(string sql)
    {
        int cursor = 0;
        ReadRequiredWord(sql, ref cursor, "MERGE");
        ReadRequiredWord(sql, ref cursor, "INTO");
        var target = ReadIdentifier(sql, ref cursor);
        var targetAlias = ReadOptionalAlias(sql, ref cursor, "USING");

        ReadRequiredWord(sql, ref cursor, "USING");
        cursor = SkipWhitespace(sql, cursor);

        string sourceQuery;
        string? sourceTable = null;
        if (cursor < sql.Length && sql[cursor] == '(')
        {
            int close = FindClosingParenthesis(sql, cursor);
            if (close < 0)
            {
                throw Syntax(sql, "unterminated USING source subquery");
            }

            sourceQuery = sql[(cursor + 1)..close].Trim();
            if (sourceQuery.Length == 0)
            {
                throw Syntax(sql, "empty USING source subquery");
            }

            cursor = close + 1;
        }
        else
        {
            sourceTable = ReadIdentifier(sql, ref cursor);
            sourceQuery = $"SELECT * FROM {sourceTable}";
        }

        var sourceAlias = ReadOptionalAlias(sql, ref cursor, "ON");
        ReadRequiredWord(sql, ref cursor, "ON");

        int whenStart = FindTopLevel(sql, cursor, null, KeywordsWhen);
        if (whenStart < 0)
        {
            throw Syntax(sql, "expected a WHEN clause");
        }

        var onCondition = sql[cursor..whenStart].Trim();
        if (onCondition.Length == 0)
        {
            throw Syntax(sql, "expected an ON condition");
        }

        var plan = new MergePlan
        {
            Target = target,
            TargetAlias = targetAlias,
            SourceQuery = sourceQuery,
            SourceQualifier = sourceAlias ?? sourceTable,
            OnCondition = onCondition,
        };

        cursor = whenStart;
        while (cursor < sql.Length)
        {
            ReadWhenClause(sql, ref cursor, plan);
        }

        return plan;
    }

    private static void ReadWhenClause(string sql, ref int cursor, MergePlan plan)
    {
        ReadRequiredWord(sql, ref cursor, "WHEN");
        bool matched = !TryReadWord(sql, ref cursor, "NOT");
        ReadRequiredWord(sql, ref cursor, "MATCHED");

        int thenStart = FindTopLevel(sql, cursor, null, KeywordsThenOrWhen);
        if (thenStart < 0 || !StartsWithKeyword(sql, thenStart, "THEN"))
        {
            throw Syntax(sql, "expected THEN after WHEN MATCHED");
        }

        string? condition = null;
        var conditionText = sql[cursor..thenStart].Trim();
        if (conditionText.Length > 0)
        {
            if (!StartsWithKeyword(conditionText, 0, "AND") || conditionText.Length <= 3)
            {
                throw Syntax(sql, "expected AND before the WHEN condition");
            }

            condition = conditionText[3..].Trim();
        }

        cursor = thenStart;
        ReadRequiredWord(sql, ref cursor, "THEN");

        int nextWhen = FindTopLevel(sql, cursor, null, KeywordsWhen);
        var actionText = (nextWhen < 0 ? sql[cursor..] : sql[cursor..nextWhen]).Trim();
        if (actionText.Length == 0)
        {
            throw Syntax(sql, "expected an action after THEN");
        }

        var clause = ParseAction(actionText, matched, condition, sql);
        if (matched)
        {
            if (plan.WhenMatched is not null)
            {
                throw Syntax(sql, "only one WHEN MATCHED clause is supported");
            }

            plan.WhenMatched = clause;
        }
        else
        {
            if (plan.WhenNotMatched is not null)
            {
                throw Syntax(sql, "only one WHEN NOT MATCHED clause is supported");
            }

            plan.WhenNotMatched = clause;
        }

        cursor = nextWhen < 0 ? sql.Length : nextWhen;
    }

    private static WhenClause ParseAction(string actionText, bool matched, string? condition, string sql)
    {
        int cursor = 0;
        var head = PeekWord(actionText, SkipWhitespace(actionText, 0));
        switch (head)
        {
            case "UPDATE":
                if (!matched)
                {
                    throw Syntax(sql, "WHEN NOT MATCHED supports INSERT only");
                }

                ReadRequiredWord(actionText, ref cursor, "UPDATE");
                ReadRequiredWord(actionText, ref cursor, "SET");
                var assignments = ParseAssignments(actionText[cursor..], sql);
                return new WhenClause
                {
                    Matched = matched,
                    Condition = condition,
                    Action = MergeAction.Update,
                    Set = assignments,
                };

            case "DELETE":
                if (!matched)
                {
                    throw Syntax(sql, "WHEN NOT MATCHED supports INSERT only");
                }

                ReadRequiredWord(actionText, ref cursor, "DELETE");
                if (actionText[cursor..].Trim().Length != 0)
                {
                    throw Syntax(sql, "unexpected text after DELETE");
                }

                return new WhenClause { Matched = matched, Condition = condition, Action = MergeAction.Delete };

            case "INSERT":
                if (matched)
                {
                    throw Syntax(sql, "WHEN MATCHED supports UPDATE or DELETE only");
                }

                return ParseInsertAction(actionText, ref cursor, condition, sql);

            default:
                throw Syntax(sql, $"unsupported MERGE action: {head}");
        }
    }

    private static WhenClause ParseInsertAction(string actionText, ref int cursor, string? condition, string sql)
    {
        ReadRequiredWord(actionText, ref cursor, "INSERT");
        var columns = new List<string>();

        int open = SkipWhitespace(actionText, cursor);
        if (open < actionText.Length && actionText[open] == '(')
        {
            int close = FindClosingParenthesis(actionText, open);
            if (close < 0)
            {
                throw Syntax(sql, "unterminated INSERT column list");
            }

            foreach (var part in SplitTopLevel(actionText[(open + 1)..close], ','))
            {
                if (part.Length == 0)
                {
                    throw Syntax(sql, "empty column in the INSERT column list");
                }

                columns.Add(UnquoteIdentifier(part));
            }

            cursor = close + 1;
        }

        ReadRequiredWord(actionText, ref cursor, "VALUES");
        var valuesText = actionText[cursor..].Trim();
        if (valuesText.Length < 2 || valuesText[0] != '(' ||
            FindClosingParenthesis(valuesText, 0) != valuesText.Length - 1)
        {
            throw Syntax(sql, "expected a parenthesised VALUES list");
        }

        var values = SplitTopLevel(valuesText[1..^1], ',');
        if (values.Count == 0 || values.Exists(static value => value.Length == 0))
        {
            throw Syntax(sql, "expected a value for every INSERT column");
        }

        if (columns.Count > 0 && columns.Count != values.Count)
        {
            throw Syntax(sql, "the INSERT column list and VALUES list differ in length");
        }

        return new WhenClause
        {
            Matched = false,
            Condition = condition,
            Action = MergeAction.Insert,
            InsertColumns = columns,
            InsertValues = values,
        };
    }

    private static List<Assignment> ParseAssignments(string text, string sql)
    {
        var assignments = new List<Assignment>();
        foreach (var part in SplitTopLevel(text, ','))
        {
            int equals = FindTopLevel(part, 0, '=', null);
            if (equals <= 0 || equals == part.Length - 1)
            {
                throw Syntax(sql, $"expected col = expression, got: {part}");
            }

            var column = UnquoteIdentifier(part[..equals]);
            var expression = part[(equals + 1)..].Trim();
            if (expression.Length == 0)
            {
                throw Syntax(sql, $"expected an expression after = for column {column}");
            }

            assignments.Add(new Assignment(column, expression));
        }

        if (assignments.Count == 0)
        {
            throw Syntax(sql, "expected SET assignments");
        }

        return assignments;
    }

    private static int SkipWhitespace(string sql, int index)
    {
        while (index < sql.Length && char.IsWhiteSpace(sql[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static string PeekWord(string sql, int index)
    {
        int end = index;
        while (end < sql.Length && IsWordChar(sql[end]))
        {
            end++;
        }

        return end == index ? string.Empty : sql[index..end].ToUpperInvariant();
    }

    private static bool StartsWithKeyword(string sql, int index, string keyword)
    {
        if (index + keyword.Length > sql.Length ||
            string.Compare(sql, index, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        int after = index + keyword.Length;
        return after >= sql.Length || !IsWordChar(sql[after]);
    }

    private static bool TryReadWord(string sql, ref int cursor, string word)
    {
        int index = SkipWhitespace(sql, cursor);
        if (!StartsWithKeyword(sql, index, word))
        {
            return false;
        }

        cursor = index + word.Length;
        return true;
    }

    private static void ReadRequiredWord(string sql, ref int cursor, string word)
    {
        if (!TryReadWord(sql, ref cursor, word))
        {
            throw Syntax(sql, $"expected {word}");
        }
    }

    private static string ReadIdentifier(string sql, ref int cursor)
    {
        cursor = SkipWhitespace(sql, cursor);
        if (cursor >= sql.Length)
        {
            throw Syntax(sql, "expected an identifier");
        }

        char first = sql[cursor];
        if (first is '"' or '`' or '[')
        {
            int end = first == '['
                ? sql.IndexOf(']', cursor + 1)
                : SqlLiteralScanner.FindClosingQuote(sql, cursor, out _);
            if (end < 0)
            {
                throw Syntax(sql, "unterminated identifier");
            }

            var raw = sql[cursor..(end + 1)];
            cursor = end + 1;
            return UnquoteIdentifier(raw);
        }

        int start = cursor;
        while (cursor < sql.Length && (IsWordChar(sql[cursor]) || sql[cursor] is '.' or '$' or '@' or '#'))
        {
            cursor++;
        }

        if (cursor == start)
        {
            throw Syntax(sql, "expected an identifier");
        }

        return sql[start..cursor];
    }

    private static string? ReadOptionalAlias(string sql, ref int cursor, string stopKeyword)
    {
        if (TryReadWord(sql, ref cursor, "AS"))
        {
            return ReadIdentifier(sql, ref cursor);
        }

        int index = SkipWhitespace(sql, cursor);
        cursor = index;
        if (index >= sql.Length || StartsWithKeyword(sql, index, stopKeyword))
        {
            return null;
        }

        if (PeekWord(sql, index) is "ON" or "USING" or "WHEN" or "THEN" or "SET" or "VALUES")
        {
            return null;
        }

        return ReadIdentifier(sql, ref cursor);
    }

    private static string UnquoteIdentifier(string token)
    {
        var trimmed = token.Trim();
        if (trimmed.Length < 2)
        {
            return trimmed;
        }

        char opening = trimmed[0];
        char closing = opening == '[' ? ']' : opening;
        if (opening is not ('"' or '`' or '[') || trimmed[^1] != closing)
        {
            return trimmed;
        }

        return trimmed[1..^1].Replace(new string(closing, 2), closing.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the next <paramref name="symbol"/> or <paramref name="keywords"/> word at parenthesis depth zero,
    /// skipping quoted text and the <c>WHEN … END</c> of a CASE expression, so a CASE inside a condition is not read
    /// as a statement keyword.
    /// </summary>
    private static int FindTopLevel(string text, int start, char? symbol, string[]? keywords)
    {
        int depth = 0;
        int caseDepth = 0;
        int index = start;
        while (index < text.Length)
        {
            char c = text[index];
            if (c is '\'' or '"' or '`' or '[')
            {
                int next = SkipQuoted(text, index);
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

            if (depth != 0)
            {
                index++;
                continue;
            }

            if (symbol is { } target && c == target)
            {
                return index;
            }

            if (keywords is not null && char.IsLetter(c) && (index == 0 || !IsWordChar(text[index - 1])))
            {
                int end = index;
                while (end < text.Length && IsWordChar(text[end]))
                {
                    end++;
                }

                var word = text.AsSpan(index, end - index);
                if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                {
                    caseDepth++;
                }
                else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    caseDepth = caseDepth > 0 ? caseDepth - 1 : 0;
                }
                else if (caseDepth == 0 && MatchesAny(word, keywords))
                {
                    return index;
                }

                index = end;
                continue;
            }

            index++;
        }

        return -1;
    }

    private static bool MatchesAny(ReadOnlySpan<char> word, string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (word.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int SkipQuoted(string text, int index)
    {
        if (text[index] == '[')
        {
            int close = text.IndexOf(']', index + 1);
            return close < 0 ? -1 : close + 1;
        }

        return SqlLiteralScanner.SkipLiteral(text.AsSpan(), index);
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        int start = 0;
        while (true)
        {
            int split = FindTopLevel(text, start, separator, null);
            if (split < 0)
            {
                parts.Add(text[start..].Trim());
                return parts;
            }

            parts.Add(text[start..split].Trim());
            start = split + 1;
        }
    }

    private static int FindClosingParenthesis(string text, int open)
    {
        int depth = 0;
        int index = open;
        while (index < text.Length)
        {
            char c = text[index];
            if (c is '\'' or '"' or '`' or '[')
            {
                int next = SkipQuoted(text, index);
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
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }

            index++;
        }

        return -1;
    }

    private static SqlSyntaxException Syntax(string sql, string reason) =>
        new($"Cannot parse MERGE statement: {reason}: {sql}", sql);

    private static void Execute(MergePlan plan, IDatabase database, string sql)
    {
        if (!database.TryGetTable(plan.Target, out var table))
        {
            throw new InvalidOperationException($"Table {plan.Target} does not exist");
        }

        var targetRows = database.ExecuteQuery($"SELECT * FROM {plan.Target}");
        var sourceRows = database.ExecuteQuery(plan.SourceQuery);

        if (!SqlScalarExpression.TryParse(plan.OnCondition, out var onNode))
        {
            throw new InvalidOperationException($"Unsupported MERGE ON condition: {plan.OnCondition}");
        }

        // Every match is decided over the rows as they were before the first write.
        var matchedPairs = new List<(Dictionary<string, object> Target, Dictionary<string, object> Source)>();
        var usedSources = new bool[sourceRows.Count];
        foreach (var target in targetRows)
        {
            int found = -1;
            for (int s = 0; s < sourceRows.Count; s++)
            {
                var merged = MergeRows(plan, target, sourceRows[s]);
                if (!SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(onNode, merged)))
                {
                    continue;
                }

                if (found >= 0)
                {
                    throw new InvalidOperationException(
                        $"MERGE INTO {plan.Target} matched more than one source row for one target row: {sql}");
                }

                found = s;
            }

            if (found >= 0)
            {
                usedSources[found] = true;
                matchedPairs.Add((target, sourceRows[found]));
            }
        }

        bool ownsTransaction = !database.IsBatchUpdateActive;
        if (ownsTransaction)
        {
            database.BeginBatchUpdate();
        }

        try
        {
            foreach (var (target, source) in matchedPairs)
            {
                if (plan.WhenMatched is null)
                {
                    continue;
                }

                var merged = MergeRows(plan, target, source);
                if (plan.WhenMatched.Condition is { } condition && !EvaluateCondition(condition, merged))
                {
                    continue;
                }

                if (plan.WhenMatched.Action == MergeAction.Update)
                {
                    ApplyUpdate(plan, target, merged, plan.WhenMatched.Set, table, database);
                }
                else if (plan.WhenMatched.Action == MergeAction.Delete)
                {
                    ApplyDelete(plan, target, table, database);
                }
            }

            if (plan.WhenNotMatched is not null)
            {
                for (int s = 0; s < sourceRows.Count; s++)
                {
                    if (usedSources[s])
                    {
                        continue;
                    }

                    var merged = MergeRows(plan, null, sourceRows[s]);
                    if (plan.WhenNotMatched.Condition is { } condition && !EvaluateCondition(condition, merged))
                    {
                        continue;
                    }

                    ApplyInsert(plan, merged, plan.WhenNotMatched, table, database);
                }
            }

            if (ownsTransaction)
            {
                database.EndBatchUpdate();
            }
        }
        catch
        {
            if (ownsTransaction)
            {
                database.CancelBatchUpdate();
            }

            throw;
        }
    }

    private static Dictionary<string, object> MergeRows(
        MergePlan plan, Dictionary<string, object>? target, Dictionary<string, object> source)
    {
        var merged = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (target is not null)
        {
            foreach (var (column, value) in target)
            {
                merged[column] = value;
                merged[$"{plan.Target}.{column}"] = value;
                if (plan.TargetAlias is { } alias)
                {
                    merged[$"{alias}.{column}"] = value;
                }
            }
        }

        foreach (var (column, value) in source)
        {
            if (plan.SourceQualifier is { } qualifier)
            {
                merged[$"{qualifier}.{column}"] = value;
            }

            // A bare name is the target's when the target has that column (the source stays reachable qualified).
            merged.TryAdd(column, value);
        }

        return merged;
    }

    private static bool EvaluateCondition(string condition, Dictionary<string, object> row)
    {
        if (!SqlScalarExpression.TryParse(condition, out var node))
        {
            throw new InvalidOperationException($"Unsupported MERGE condition: {condition}");
        }

        return SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(node, row));
    }

    private static object? EvaluateValue(string expression, Dictionary<string, object> row)
    {
        if (!SqlScalarExpression.TryParse(expression, out var node))
        {
            throw new InvalidOperationException($"Unsupported MERGE expression: {expression}");
        }

        return SqlScalarExpression.Evaluate(node, row);
    }

    private static void ApplyUpdate(
        MergePlan plan,
        Dictionary<string, object> target,
        Dictionary<string, object> merged,
        List<Assignment> set,
        ITable table,
        IDatabase database)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var sql = new StringBuilder().Append("UPDATE ").Append(plan.Target).Append(" SET ");
        for (int i = 0; i < set.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            if (SqlSetDefault.IsDefaultKeyword(set[i].Expression))
            {
                // `UPDATE SET col = DEFAULT` takes the column's default on the UPDATE path (SqlSetDefault).
                sql.Append(set[i].Column).Append(" = DEFAULT");
                continue;
            }

            sql.Append(set[i].Column).Append(" = @m").Append(i);
            parameters[$"@m{i}"] = EvaluateValue(set[i].Expression, merged);
        }

        AppendIdentity(plan.Target, table, target, sql, parameters);
        database.ExecuteSQL(sql.ToString(), parameters);
    }

    private static void ApplyDelete(
        MergePlan plan, Dictionary<string, object> target, ITable table, IDatabase database)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var sql = new StringBuilder().Append("DELETE FROM ").Append(plan.Target);
        AppendIdentity(plan.Target, table, target, sql, parameters);
        database.ExecuteSQL(sql.ToString(), parameters);
    }

    private static void ApplyInsert(
        MergePlan plan,
        Dictionary<string, object> merged,
        WhenClause clause,
        ITable table,
        IDatabase database)
    {
        IReadOnlyList<string> columns = clause.InsertColumns.Count > 0 ? clause.InsertColumns : table.Columns;
        if (columns.Count != clause.InsertValues.Count)
        {
            throw new InvalidOperationException(
                $"MERGE INTO {plan.Target}: INSERT has {columns.Count} columns but {clause.InsertValues.Count} values");
        }

        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var sql = new StringBuilder().Append("INSERT INTO ").Append(plan.Target).Append(" (");
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            sql.Append(columns[i]);
            parameters[$"@v{i}"] = EvaluateValue(clause.InsertValues[i], merged);
        }

        sql.Append(") VALUES (");
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(", ");
            }

            sql.Append("@v").Append(i);
        }

        sql.Append(')');
        database.ExecuteSQL(sql.ToString(), parameters);
    }

    /// <summary>
    /// Appends the WHERE predicate that names exactly one target row: its primary-key columns when the table declares a
    /// usable key (present in the row), otherwise every target column — the row as it was read, so the UPDATE or DELETE
    /// touches that row and no other.
    /// </summary>
    private static void AppendIdentity(
        string target,
        ITable table,
        Dictionary<string, object> row,
        StringBuilder sql,
        Dictionary<string, object?> parameters)
    {
        sql.Append(" WHERE ");
        bool first = true;
        int parameterIndex = 0;
        foreach (var column in KeyColumns(table, row))
        {
            if (!TryGetValue(row, column, out var value))
            {
                continue;
            }

            if (!first)
            {
                sql.Append(" AND ");
            }

            first = false;
            if (value is null or DBNull)
            {
                sql.Append(column).Append(" IS NULL");
                continue;
            }

            var name = $"@w{parameterIndex++}";
            parameters[name] = value;
            sql.Append(column).Append(" = ").Append(name);
        }

        if (first)
        {
            throw new InvalidOperationException($"MERGE INTO {target}: cannot identify the target row");
        }
    }

    private static IReadOnlyList<string> KeyColumns(ITable table, Dictionary<string, object> row)
    {
        var ordinals = table.PrimaryKeyOrdinals;
        bool usable = ordinals.Count > 0;
        foreach (var ordinal in ordinals)
        {
            if (ordinal < 0 || ordinal >= table.Columns.Count ||
                !TryGetValue(row, table.Columns[ordinal], out _))
            {
                usable = false;
                break;
            }
        }

        if (!usable)
        {
            return table.Columns;
        }

        var keys = new List<string>(ordinals.Count);
        foreach (var ordinal in ordinals)
        {
            keys.Add(table.Columns[ordinal]);
        }

        return keys;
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
            if (string.Equals(key, column, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }
}

