// <copyright file="SqlWhereEvaluator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SharpCoreDB.DataStructures;

/// <summary>
/// The engine's WHERE evaluator — one implementation of the predicate semantics shared by the single-writer
/// <c>Table</c> and the multi-writer <c>MvccTable</c> (phase 2b-2 slice 7 of requirement R-CW,
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): three-valued <c>NOT</c>, bare truth tests, computed operands
/// (<c>strftime(...) = ...</c>), <c>IN</c>/<c>NOT IN</c> lists, <c>LIKE</c>/<c>BETWEEN</c>/<c>GLOB</c>, collation- and
/// locale-aware string comparison and affinity-aware comparison of numbers. A predicate means the same thing in
/// either layout because both call this class.
/// </summary>
/// <remarks>
/// The schema — column order, per-column collation, per-column locale — is read through the delegates the owner
/// hands in, so the evaluator follows the owner's schema as it changes (an applied schema, a reopened table) instead
/// of keeping a copy that could drift.
/// </remarks>
/// <param name="columns">The owner's column names, in order.</param>
/// <param name="collations">The owner's per-column collations.</param>
/// <param name="localeNames">The owner's per-column <c>LOCALE(...)</c> names.</param>
internal sealed class SqlWhereEvaluator(
    Func<IReadOnlyList<string>> columns,
    Func<IReadOnlyList<CollationType>> collations,
    Func<IReadOnlyList<string?>> localeNames)
{
    private const int WherePartsCacheCapacity = 4096;

    private static readonly string[] SchemaLessColumns = [];
    private static readonly CollationType[] SchemaLessCollations = [];
    private static readonly string?[] SchemaLessLocales = [];

    /// <summary>
    /// The shared evaluator over a row that carries no schema (a joined row, a subquery row): column collations are
    /// binary and the compiled condition compiler carries the semantics. Used by the join/subquery adapters that used
    /// to keep their own predicate readers (epic #989, step 1 follow-up).
    /// </summary>
    private static readonly SqlWhereEvaluator SchemaLess = new(
        () => SchemaLessColumns,
        () => SchemaLessCollations,
        () => SchemaLessLocales);

    /// <summary>
    /// Evaluates <paramref name="where"/> against a schema-less row with the engine's shared WHERE semantics.
    /// </summary>
    /// <param name="row">The row (bare or alias-qualified columns).</param>
    /// <param name="where">The SQL predicate, or <c>null</c>/empty to match every row.</param>
    /// <returns><c>true</c> when the row satisfies the predicate.</returns>
    internal static bool MatchesRow(Dictionary<string, object> row, string? where) =>
        SchemaLess.Matches(row, where);

    /// <summary>
    /// Memoizes the row-independent WHERE pre-parse — the outer-parenthesis strip and the top-level whitespace
    /// tokenization — keyed by the exact WHERE text. The evaluator runs per row on the directory scan and StructRow
    /// paths, and <c>SplitTopLevelWhitespace</c> allocates a List plus one substring per token on every call, so this
    /// turns per-row allocations into per-unique-WHERE ones. Bounded the same way as the plan-cache memos (a volatile
    /// counter that only ever over-clears).
    /// </summary>
    private static readonly ConcurrentDictionary<string, (string Where, List<string> Parts)> WherePartsCache =
        new(StringComparer.Ordinal);

    private static int _wherePartsCacheCount;

    /// <summary>
    /// Evaluates <paramref name="where"/> against <paramref name="row"/> with the engine's WHERE semantics — the
    /// evaluator <c>ExecuteQuery</c> uses in both layouts.
    /// </summary>
    /// <param name="row">The candidate row (column name → value).</param>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty to match every row.</param>
    /// <returns><c>true</c> when the row satisfies the predicate.</returns>
    /// <exception cref="InvalidOperationException">The predicate is a shape this evaluator cannot answer.</exception>
    /// <summary>
    /// Compiles <paramref name="where"/> once per scan into a predicate over a <see cref="StructRow"/> and the
    /// table's column-name-to-ordinal map (Spec 019 T023, #1136). The compiled condition tree evaluates directly from
    /// the row without materialising a dictionary per row. Returns <c>false</c> — "use the caller's legacy path" —
    /// when the condition touches a schema-declared collation/locale (the compiled evaluator compares ordinal text
    /// unless the statement itself says <c>COLLATE</c>) or when the condition is outside the compiled subset.
    /// </summary>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty for an always-true predicate.</param>
    /// <param name="columnIndexMap">The table's column names mapped to ordinals (case-insensitive).</param>
    /// <param name="predicate">The compiled predicate when this method returns <c>true</c>.</param>
    /// <returns><c>true</c> when the compiled StructRow predicate can answer the condition.</returns>
    internal bool TryCompileStructPredicate(
        string? where,
        Dictionary<string, int> columnIndexMap,
        out Func<StructRow, bool> predicate)
    {
        if (string.IsNullOrEmpty(where))
        {
            predicate = static _ => true;
            return true;
        }

        if (TouchesLegacyOnlyCollation(where))
        {
            predicate = static _ => false;
            return false;
        }

        var compiled = SqlScalarExpression.CompileStructPredicate(where, ColumnCollationOf);
        if (compiled is null)
        {
            predicate = static _ => false;
            return false;
        }

        predicate = row => compiled(row, columnIndexMap);
        return true;
    }

    /// <summary>
    /// Compiles <paramref name="where"/> once per scan into a predicate over a materialised dictionary row.
    /// Returns <c>false</c> when the condition touches a schema-declared collation/locale or is outside the
    /// compiled subset, so the caller keeps the legacy evaluator.
    /// </summary>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty for an always-true predicate.</param>
    /// <param name="predicate">The compiled predicate when this method returns <c>true</c>.</param>
    /// <returns><c>true</c> when the compiled dictionary predicate can answer the condition.</returns>
    internal bool TryCompileDictionaryPredicate(
        string? where,
        out Func<Dictionary<string, object>, bool> predicate)
    {
        if (string.IsNullOrEmpty(where))
        {
            predicate = static _ => true;
            return true;
        }

        if (TouchesLegacyOnlyCollation(where))
        {
            predicate = static _ => false;
            return false;
        }

        var compiled = SqlScalarExpression.CompileDictionaryPredicate(where, ColumnCollationOf);
        if (compiled is null)
        {
            predicate = static _ => false;
            return false;
        }

        predicate = compiled;
        return true;
    }

    public bool Matches(Dictionary<string, object> row, string? where)
    {
        if (string.IsNullOrEmpty(where)) return true;

        // Issue #1098 (outside review, epic #989 step 1): route the whole condition through the compiled expression
        // evaluator first, so SELECT, UPDATE and DELETE answer a predicate the same way on both storage layouts.
        // The whitespace-token walker below reads `n IS 10` as an unknown operator that matched every row, `n-10`
        // and `+n = 10` as column names no row has, `NOT n` as the boolean complement of NULL (which SQLite keeps
        // unknown) and compound conditions without spaces around OR as one token — while the compiled evaluator
        // implements SQLite's three-valued logic, IS [NOT], arithmetic and expression operands. A condition that
        // reads a column declaring a non-binary collation or a locale stays on the legacy path below, which applies
        // that collation to the comparison; a shape the compiled evaluator does not cover (REGEXP, MATCH, a
        // subquery, a tuple IN) returns "not mine" and falls through to the legacy path as before.
        if (!TouchesLegacyOnlyCollation(where) &&
            SqlScalarExpression.TryEvaluateAnyCondition(row, where, out var compiledMatch, ColumnCollationOf))
        {
            return compiledMatch;
        }

        // Strip outer parentheses and tokenize on top-level whitespace once per unique WHERE (memoized above)
        // instead of on every row: SplitTopLevelWhitespace allocates a List + one substring per token.
        (string Where, List<string> Parts) parsed = GetWhereParts(where);
        where = parsed.Where;
        var parts = parsed.Parts;

        // SQL three-valued NOT: NOT (comparison) is UNKNOWN when the comparison meets a NULL, so the row is not
        // returned — not the boolean complement of a NULL-as-false comparison. `NOT IN` / `NOT LIKE` and a bare
        // `NOT col` truth test keep their own paths (TryParseNot only matches the parenthesised whole form).
        if (SqlInPredicate.TryParseNot(where, out var negatedInner))
        {
            return !SqlInPredicate.IsUnknown(row, negatedInner) && !Matches(row, negatedInner);
        }
        if (parts.Count < 3)
        {
            // Issue #1003: a comparison written without spaces (`n<20`, `t.n<20`, `a<>'y'`) is ONE token, so the
            // whitespace splitter cannot see the operator and the truth test below read the whole token as a column
            // name: `WHERE n<20` matched no row and `WHERE NOT n<20` matched every row. Compile it as a comparison
            // instead (ungated — there is no whitespace to key a gate on); a shape that still cannot be compiled is
            // refused at the bottom of this block instead of matching nothing or everything.
            string? inline = parts.Count == 1
                ? parts[0]
                : parts.Count == 2 && parts[0].Equals("NOT", StringComparison.OrdinalIgnoreCase) ? parts[1] : null;
            if (inline is not null && HasInlineComparisonOperator(inline))
            {
                if (!SqlScalarExpression.TryEvaluateAnyCondition(row, inline, out var inlineMatch))
                {
                    // The acceptance of #1003: a WHERE text the evaluator does not understand is refused — it never
                    // means "no row" or "every row" (the same rule as #977).
                    throw new InvalidOperationException($"WHERE predicate is not supported: {where}");
                }

                return parts.Count == 2
                    ? !SqlInPredicate.IsUnknown(row, inline) && !inlineMatch
                    : inlineMatch;
            }

            // A single column reference is SQLite's truth test (`WHERE is_active`), optionally negated
            // (`WHERE NOT is_active`) — both are the shapes linq2db's SQLite dialect emits for a boolean property
            // used as a predicate. Treating it as "no condition" returned every row.
            if (TryEvaluateTruthTest(row, parts, out var truth))
            {
                return truth;
            }

            // A predicate this evaluator cannot split — `MATCH(title) AGAINST('engine')` is two tokens — used to fall
            // through to `return true` and match every row, so a filter the engine cannot answer returned the whole
            // table: a wrong answer, not a missing feature. Evaluate it as a boolean expression and refuse anything
            // else, the way SQLite reports "no such function" instead of ignoring the clause.
            // A computed value or a literal is SQLite's truth test: glob('a*', name) is 1 or 0, not a bool, and
            // WHERE 1 matches every row.
            if (SqlScalarExpression.TryParse(where, out var predicate)
                && (!SqlScalarExpression.IsColumn(predicate) || SqlScalarExpression.Evaluate(predicate, row) is bool))
            {
                return SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(predicate, row));
            }

            throw new InvalidOperationException($"WHERE predicate is not supported: {where}");
        }

        // ✅ Issue #348: split compound conditions on top-level AND/OR and evaluate each operand recursively (via the
        // full single-condition evaluator below). A space-token walker could not handle parenthesized sub-expressions
        // such as "a = 1 AND (b = 2 OR c = 3)". BETWEEN contains "AND" as part of its syntax, so it is excluded from
        // the split (same guard as SingleFileTable.EvaluateCondition).
        bool hasBetween = where.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase);
        if (!hasBetween)
        {
            var orParts = SqlInPredicate.SplitTopLevelLogical(where, "OR");
            if (orParts.Count > 1)
            {
                return orParts.Any(part => Matches(row, part));
            }

            var andParts = SqlInPredicate.SplitTopLevelLogical(where, "AND");
            if (andParts.Count > 1)
            {
                return andParts.All(part => Matches(row, part));
            }
        }

        // A computed operand — strftime('%Y', at) = '2026', length(name) > 3, CAST(… AS INTEGER) = 5 — is evaluated
        // by the shared scalar evaluator. Below, the left token is read as a column name, so such a condition used to
        // match no row: every date filter linq2db's SQLite dialect writes takes this shape.
        if (SqlScalarExpression.TryEvaluateCondition(row, where, out var computedMatch))
        {
            return computedMatch;
        }

        // ✅ Issue #339/#340: support IN / NOT IN lists for all column types, including SQLite VALUES forms and
        // tuple predicates. Parsing is shared via SqlInPredicate so every path evaluates the full parenthesized list.
        if (SqlInPredicate.TryParsePredicate(where, out var inPredicate))
        {
            return SqlInPredicate.MatchesWhere(row, inPredicate);
        }

        // ✅ Parity: delegate LIKE / NOT LIKE / BETWEEN (single-condition form) to the shared SqlParser evaluator,
        // which implements SQL-correct semantics (NULL never matches LIKE, %/_ patterns, BETWEEN inclusive). These
        // used to fall through the switch's default → return true (no filtering).
        var columnName = parts[0].Trim('"', '[', ']', '`');

        // ✅ FIX: Strip table alias prefix from column names (e.g., "u"."Username" → Username).
        // EF Core generates SQL with aliased column references; after splitting on spaces and trimming quotes the
        // column reference becomes u"."ColumnName, so only the name after the last dot-quote separator is kept.
        var dotIdx = columnName.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < columnName.Length - 1)
        {
            columnName = columnName[(dotIdx + 1)..].Trim('"', '[', ']', '`');
        }

        if (parts.Count >= 2 &&
            (parts[1].Equals("LIKE", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("NOT LIKE", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("BETWEEN", StringComparison.OrdinalIgnoreCase)))
        {
            // The shared evaluator looks the column up as written, so it is handed the bare name: linq2db's
            // `[n].[body] LIKE 'two%' ESCAPE '~'` (and `n.body LIKE ...`) matched no row in directory storage.
            var inlineLike = string.Join(' ', parts.Skip(1).Prepend(columnName));
            if (SqlScalarExpression.TryEvaluateAnyCondition(row, inlineLike, out var likeMatch))
            {
                return likeMatch;
            }

            throw new InvalidOperationException($"WHERE predicate is not supported: {where}");
        }

        // col [NOT] GLOB pattern: answered by the shared evaluator. It reached the comparison below, which has no GLOB,
        // and matched no row.
        if (parts.Count >= 3 &&
            (parts[1].Equals("GLOB", StringComparison.OrdinalIgnoreCase) ||
             (parts[1].Equals("NOT", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("GLOB", StringComparison.OrdinalIgnoreCase))) &&
            SqlScalarExpression.TryEvaluateAnyCondition(row, string.Join(' ', parts.Skip(1).Prepend(columnName)), out var globMatch))
        {
            return globMatch;
        }

        // Handle IS NOT NULL (4 tokens: column IS NOT NULL)
        if (parts.Count >= 4
            && parts[1].Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && parts[3].Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return row.TryGetValue(columnName, out var v) && v is not null && v is not DBNull;
        }

        // Handle IS NULL (3 tokens: column IS NULL)
        if (parts[1].Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return !row.TryGetValue(columnName, out var v) || v is null || v is DBNull;
        }

        var op = parts[1];
        var rawValueToken = parts[2];
        var value = SqlLiteralScanner.Unquote(rawValueToken);

        // Handle multi-word operators: NOT REGEXP, NOT LIKE, NOT IN (4 tokens: col NOT OP val)
        if (parts.Count >= 4
            && parts[1].Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && (parts[2].Equals("REGEXP", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("LIKE", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("IN", StringComparison.OrdinalIgnoreCase)))
        {
            op = $"NOT {parts[2].ToUpperInvariant()}";
            rawValueToken = parts[3];
            value = SqlLiteralScanner.Unquote(rawValueToken);
        }

        var literal = SqlScalarExpression.ParseComparisonLiteral(rawValueToken);

        // A NULL (DBNull) never satisfies a comparison: =, <>, != and the orderings are all UNKNOWN, so the row is
        // excluded. IS NULL / IS NOT NULL are handled above and keep working.
        if (!row.TryGetValue(columnName, out var rowValue) || rowValue is null or DBNull)
            return false;

        if (rowValue is string)
        {
            var colIdx = IndexOf(columnName);
            var collationList = collations();
            var collation = colIdx >= 0 && colIdx < collationList.Count
                ? collationList[colIdx]
                : CollationType.Binary;
            var localeList = localeNames();
            var localeName = colIdx >= 0 && colIdx < localeList.Count
                ? localeList[colIdx]
                : null;

            if (collation == CollationType.Locale && !string.IsNullOrWhiteSpace(localeName))
            {
                return EvaluateConditionWithLocale(row, columnName, op, value, localeName);
            }

            return EvaluateConditionWithCollation(row, columnName, op, SqlScalarExpression.ToText(literal));
        }

        // SQLite's comparison rules with the column's affinity: a numeric column converts a numeric-looking text
        // literal ('7.0' is the real 7.0, so an integer 7 equals it), while a text column converts a number to text.
        if (!SqlScalarExpression.TryCompareWithAffinity(
                rowValue,
                SqlScalarExpression.InferAffinityFromValue(rowValue),
                literal,
                SqlScalarExpression.CompareAffinity.None,
                false,
                out var comparison))
        {
            return false;
        }

        return op switch
        {
            "=" => comparison == 0,
            "!=" or "<>" => comparison != 0,
            ">" => comparison > 0,
            "<" => comparison < 0,
            ">=" => comparison >= 0,
            "<=" => comparison <= 0,
            _ => true, // Unsupported operator - don't filter
        };
    }

    /// <summary>Evaluates a condition against a row with the column's collation (the <c>COLLATE</c> path).</summary>
    /// <param name="row">The row being tested.</param>
    /// <param name="columnName">The column to check.</param>
    /// <param name="operatorStr">The comparison operator (=, &lt;&gt;, &gt;, &lt;, &gt;=, &lt;=, LIKE, IN, ...).</param>
    /// <param name="value">The value to compare against.</param>
    /// <returns><c>true</c> when the condition is satisfied.</returns>
    public bool EvaluateConditionWithCollation(
        Dictionary<string, object> row,
        string columnName,
        string operatorStr,
        object value)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columnName);
        ArgumentNullException.ThrowIfNull(operatorStr);

        // ✅ OPTIMIZATION: Get column index once
        if (!row.TryGetValue(columnName, out var rowValue))
            return false;

        // Get column collation
        int colIdx = IndexOf(columnName);
        var collationList = collations();
        var collation = colIdx >= 0 && colIdx < collationList.Count
            ? collationList[colIdx]
            : CollationType.Binary;

        // Convert both values to strings for comparison (or use typed comparison if applicable)
        string? rowValueStr = rowValue?.ToString();
        string? valueStr = value?.ToString();

        // Normalize operator (handle case variations)
        var op = operatorStr.ToUpperInvariant().Trim();

        return op switch
        {
            // Equality operators
            "=" => CollationComparator.Equals(rowValueStr, valueStr, collation),
            "<>" or "!=" => !CollationComparator.Equals(rowValueStr, valueStr, collation),

            // Comparison operators
            ">" => CollationComparator.Compare(rowValueStr, valueStr, collation) > 0,
            "<" => CollationComparator.Compare(rowValueStr, valueStr, collation) < 0,
            ">=" => CollationComparator.Compare(rowValueStr, valueStr, collation) >= 0,
            "<=" => CollationComparator.Compare(rowValueStr, valueStr, collation) <= 0,

            // LIKE operator - pattern matching with collation
            "LIKE" => CollationComparator.Like(rowValueStr, valueStr, collation),
            "NOT LIKE" => !CollationComparator.Like(rowValueStr, valueStr, collation),

            // REGEXP operator
            "REGEXP" => rowValueStr is not null && valueStr is not null
                && System.Text.RegularExpressions.Regex.IsMatch(rowValueStr, valueStr, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)),
            "NOT REGEXP" => rowValueStr is null || valueStr is null
                || !System.Text.RegularExpressions.Regex.IsMatch(rowValueStr, valueStr, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)),

            // IN operator - check if value is in a comma-separated list
            "IN" => EvaluateInOperator(rowValueStr, valueStr, collation),
            "NOT IN" => !EvaluateInOperator(rowValueStr, valueStr, collation),

            _ => false
        };
    }

    /// <summary>Evaluates a condition with a named locale (the <c>COLLATE LOCALE("xx_XX")</c> path).</summary>
    /// <param name="row">The row being tested.</param>
    /// <param name="columnName">The column to check.</param>
    /// <param name="operatorStr">The comparison operator (=, &lt;&gt;, &gt;, &lt;, &gt;=, &lt;=, LIKE, IN, ...).</param>
    /// <param name="value">The value to compare against.</param>
    /// <param name="localeName">The locale name; <c>null</c>/empty falls back to the collation path.</param>
    /// <returns><c>true</c> when the condition is satisfied.</returns>
    public bool EvaluateConditionWithLocale(
        Dictionary<string, object> row,
        string columnName,
        string operatorStr,
        object value,
        string? localeName = null)
    {
        // If no locale specified, fall back to standard evaluation
        if (string.IsNullOrEmpty(localeName))
        {
            return EvaluateConditionWithCollation(row, columnName, operatorStr, value);
        }

        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columnName);
        ArgumentNullException.ThrowIfNull(operatorStr);

        if (!row.TryGetValue(columnName, out var rowValue))
            return false;

        string? rowValueStr = rowValue?.ToString();
        string? valueStr = value?.ToString();

        var op = operatorStr.ToUpperInvariant().Trim();

        return op switch
        {
            "=" => CollationComparator.Equals(rowValueStr, valueStr, localeName),
            "<>" or "!=" => !CollationComparator.Equals(rowValueStr, valueStr, localeName),

            ">" => CollationComparator.Compare(rowValueStr, valueStr, localeName) > 0,
            "<" => CollationComparator.Compare(rowValueStr, valueStr, localeName) < 0,
            ">=" => CollationComparator.Compare(rowValueStr, valueStr, localeName) >= 0,
            "<=" => CollationComparator.Compare(rowValueStr, valueStr, localeName) <= 0,

            "LIKE" => CollationComparator.Like(rowValueStr, valueStr, localeName),
            "NOT LIKE" => !CollationComparator.Like(rowValueStr, valueStr, localeName),

            "IN" => EvaluateInOperatorWithLocale(rowValueStr, valueStr, localeName),
            "NOT IN" => !EvaluateInOperatorWithLocale(rowValueStr, valueStr, localeName),

            _ => false
        };
    }

    /// <summary>
    /// Evaluates the IN operator: "column IN (val1, val2, val3)" — collation-aware for each comparison.
    /// </summary>
    private static bool EvaluateInOperator(string? rowValue, string? listStr, CollationType collation)
    {
        if (string.IsNullOrEmpty(listStr))
            return false;

        // Parse comma-separated list (remove parentheses, spaces). SplitTopLevelComma keeps a comma inside a
        // quoted item together, and Unquote reads the item with SQL's rules ('' is one quote).
        var list = SqlInPredicate.SplitTopLevelComma(listStr.Trim('(', ')'))
            .Select(s => SqlLiteralScanner.Unquote(s.Trim()))
            .ToList();

        // Check if rowValue equals any item in the list
        foreach (var item in list)
        {
            if (CollationComparator.Equals(rowValue, item, collation))
                return true;
        }

        return false;
    }

    /// <summary>Evaluates the IN operator with locale-aware comparison.</summary>
    private static bool EvaluateInOperatorWithLocale(string? rowValue, string? listStr, string localeName)
    {
        if (string.IsNullOrEmpty(listStr))
            return false;

        var list = SqlInPredicate.SplitTopLevelComma(listStr.Trim('(', ')'))
            .Select(s => SqlLiteralScanner.Unquote(s.Trim()))
            .ToList();

        foreach (var item in list)
        {
            if (CollationComparator.Equals(rowValue, item, localeName))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Issue #1003: whether a WHERE token carries a comparison operator without surrounding whitespace
    /// (<c>n&lt;20</c>, <c>t.n&gt;=3</c>, <c>a&lt;&gt;'y'</c>). A token that starts with a single quote is a string
    /// literal and may contain any of these characters, so it is not read as a comparison.
    /// </summary>
    /// <param name="token">The token from the top-level whitespace splitter.</param>
    /// <returns><c>true</c> when the token contains a comparison operator character.</returns>
    private static bool HasInlineComparisonOperator(string token)
    {
        if (token.Length < 3 || token[0] == '\'')
        {
            return false;
        }

        return token.IndexOfAny(['<', '>', '=', '!']) >= 0;
    }

    /// <summary>
    /// Evaluates a WHERE clause that is a bare column reference, or <c>NOT</c> followed by one — SQLite's truth
    /// test. Returns <c>false</c> when the tokens are not of that shape, so the caller keeps its own handling.
    /// </summary>
    /// <param name="row">The row being tested.</param>
    /// <param name="parts">The tokenized condition.</param>
    /// <param name="result">The truth value, when the shape matched.</param>
    /// <returns><c>true</c> when the condition was a truth test.</returns>
    private static bool TryEvaluateTruthTest(Dictionary<string, object> row, List<string> parts, out bool result)
    {
        result = false;
        bool negate = false;
        string? reference = null;

        if (parts.Count == 1)
        {
            reference = parts[0];
        }
        else if (parts.Count == 2 && parts[0].Equals("NOT", StringComparison.OrdinalIgnoreCase))
        {
            negate = true;
            reference = parts[1];
        }

        if (reference is null)
        {
            return false;
        }

        var text = reference.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var qualifier = text.LastIndexOf('.');
        var column = (qualifier > 0 ? text[(qualifier + 1)..] : text).Trim('"', '[', ']', '`');
        if (column.Length == 0 || char.IsDigit(column[0]))
        {
            return false;
        }

        bool truth = SqlBooleanValue.IsNameTrue(row, column);
        result = negate ? !truth : truth;
        return true;
    }

    /// <summary>The memoized outer-parenthesis strip and top-level tokenization of a WHERE text.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (string Where, List<string> Parts) GetWhereParts(string where)
    {
        if (WherePartsCache.TryGetValue(where, out var cached))
        {
            return cached;
        }

        var stripped = SqlInPredicate.StripOuterParentheses(where);
        var parts = SqlLiteralScanner.SplitTopLevelWhitespace(stripped);

        if (System.Threading.Volatile.Read(ref _wherePartsCacheCount) >= WherePartsCacheCapacity)
        {
            WherePartsCache.Clear();
            System.Threading.Interlocked.Exchange(ref _wherePartsCacheCount, 0);
        }

        if (WherePartsCache.TryAdd(where, (stripped, parts)))
        {
            System.Threading.Interlocked.Increment(ref _wherePartsCacheCount);
        }

        return (stripped, parts);
    }

    /// <summary>
    /// The declared collation of <paramref name="columnName"/> in this evaluator's schema, or BINARY when the schema
    /// has no such column. The compiled condition evaluator asks this once per comparison operand (issue #1163).
    /// </summary>
    /// <param name="columnName">The bare column name.</param>
    /// <returns>The column's declared collation.</returns>
    private CollationType ColumnCollationOf(string columnName)
    {
        var names = columns();
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], columnName, StringComparison.OrdinalIgnoreCase))
            {
                var collationList = collations();
                return i < collationList.Count ? collationList[i] : CollationType.Binary;
            }
        }

        return CollationType.Binary;
    }

    /// <summary>
    /// Whether <paramref name="where"/> names a column whose collation the compiled evaluator cannot answer yet
    /// (locale-aware collations). NOCASE and RTRIM are handled by the compiled evaluator through the column-collation
    /// resolver (issue #1163); the other collations keep the legacy collation-aware path.
    /// </summary>
    /// <param name="where">The WHERE condition text.</param>
    /// <returns><c>true</c> when the condition must use the legacy evaluator.</returns>
    private bool TouchesLegacyOnlyCollation(string where)
    {
        var collationList = collations();
        var localeList = localeNames();
        int count = Math.Max(collationList.Count, localeList.Count);
        if (count == 0)
        {
            return false;
        }

        var names = columns();
        for (int i = 0; i < count; i++)
        {
            bool legacyOnly = (i < collationList.Count &&
                               collationList[i] is not (CollationType.Binary or CollationType.NoCase or CollationType.RTrim))
                || (i < localeList.Count && !string.IsNullOrWhiteSpace(localeList[i]));
            if (legacyOnly && i < names.Count && MentionsColumn(where, names[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="column"/> appears as a whole identifier in <paramref name="where"/>.</summary>
    /// <param name="where">The condition text.</param>
    /// <param name="column">The column name.</param>
    /// <returns><c>true</c> when the name occurs at identifier boundaries.</returns>
    private static bool MentionsColumn(string where, string column)
    {
        if (column.Length == 0 || where.Length < column.Length)
        {
            return false;
        }

        int at = 0;
        while ((at = where.IndexOf(column, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int after = at + column.Length;
            bool beforeOk = at == 0 || !IsIdentifierChar(where[at - 1]);
            bool afterOk = after >= where.Length || !IsIdentifierChar(where[after]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            at++;
        }

        return false;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    /// <summary>The owner's column index for <paramref name="columnName"/>, or -1 — the same ordinal lookup <c>List&lt;string&gt;.IndexOf</c> does.</summary>
    private int IndexOf(string columnName)
    {
        var names = columns();
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], columnName, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

