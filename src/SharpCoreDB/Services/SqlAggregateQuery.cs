// <copyright file="SqlAggregateQuery.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// One item of an aggregate query's select list (<c>SELECT grp, COUNT(*) AS n, MAX(name) FROM t GROUP BY grp</c>): an
/// aggregate call over a column, <c>*</c> or an expression, with or without DISTINCT, or a plain value read from the
/// group's first row.
/// </summary>
internal sealed class AggregateSelectItem
{
    private static readonly Regex AggregateCallPattern = new(
        @"^(?<function>COUNT|SUM|AVG|MIN|MAX|TOTAL)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex EmbeddedAggregatePattern = new(
        @"(?<![\w.$@])(?:COUNT|SUM|AVG|MIN|MAX|TOTAL)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TrailingAliasPattern = new(
        @"^(?<expression>.+?)\s+(?:AS\s+)?(?<alias>[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TrailingCollationPattern = new(
        @"^(?<operand>.+?)\s+COLLATE\s+(?<name>[A-Za-z_]\w*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ColumnReferencePattern = new(
        @"^(?:(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)\s*\.\s*)?(?:[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private AggregateSelectItem(string expression, string? alias)
    {
        Expression = expression;
        Alias = alias;
        OutputName = alias ?? expression;
    }

    /// <summary>Gets the item's expression, without its alias.</summary>
    public string Expression { get; }

    /// <summary>Gets the item's alias, unquoted, or <see langword="null"/>.</summary>
    public string? Alias { get; }

    /// <summary>Gets the aggregate function in upper case, or <see langword="null"/> for a plain value.</summary>
    public string? Aggregate { get; private set; }

    /// <summary>Gets whether the aggregate reads each distinct value once.</summary>
    public bool Distinct { get; private set; }

    /// <summary>
    /// Gets the collation the item's value compares with: the argument's for an aggregate, the expression's otherwise.
    /// It is the one an explicit <c>COLLATE</c> names, or the declared collation of a column read bare.
    /// </summary>
    public CollationType Collation { get; private set; }

    /// <summary>Gets the value read from a row: the aggregate's argument, or the plain value; <see langword="null"/> for <c>*</c>.</summary>
    public Func<Dictionary<string, object>, object?>? ValueOf { get; private set; }

    /// <summary>Gets the key the item is written to in the result row.</summary>
    public string OutputName { get; private set; }

    /// <summary>
    /// Gets the aggregate calls inside an expression item (<c>MAX(id) - MIN(id)</c>), each read by <see cref="ValueOf"/>
    /// as a column of the name given; empty for any other item.
    /// </summary>
    private List<(string Placeholder, AggregateSelectItem Call)> EmbeddedCalls { get; } = [];

    /// <summary>Reads one select-list item.</summary>
    /// <param name="item">The item's text.</param>
    /// <returns>The item.</returns>
    /// <param name="item">The select item's text.</param>
    /// <param name="columnCollation">The declared collation of a column, by name; <see langword="null"/> for none.</param>
    public static AggregateSelectItem Parse(string item, Func<string, CollationType>? columnCollation = null)
    {
        // `expr AS alias` or `expr alias`, taken only when what precedes the alias reads as an expression, so `a || b`
        // is not read as `a ||` aliased b. The scalar parser alone does not read COUNT(*), so `COUNT(*) AS n` and
        // `COUNT(*) * 10 + aid AS score` kept their alias as part of the expression.
        var expression = item;
        string? alias = null;
        var aliased = TrailingAliasPattern.Match(item);
        if (aliased.Success && IsReadable(aliased.Groups["expression"].Value.Trim()))
        {
            expression = aliased.Groups["expression"].Value.Trim();
            alias = aliased.Groups["alias"].Value.Trim('`', '"', '[', ']');
        }

        var parsed = new AggregateSelectItem(expression, alias);
        if (IsAggregateCall(expression, out var function, out var argument))
        {
            parsed.Aggregate = function;
            if (argument.StartsWith("DISTINCT", StringComparison.OrdinalIgnoreCase) &&
                argument.Length > 8 && char.IsWhiteSpace(argument[8]))
            {
                parsed.Distinct = true;
                argument = argument[8..].Trim();
            }

            parsed.Collation = CollationOf(argument, columnCollation);
            parsed.ValueOf = argument == "*"
                ? null
                : ValueReader(argument) ?? throw new InvalidOperationException($"Aggregate argument is not supported: {argument}");
            if (argument == "*" && function != "COUNT")
            {
                throw new InvalidOperationException($"{function}(*) is not an aggregate.");
            }
        }
        else
        {
            // An expression around aggregate calls: each call is computed over the group and read back as a column.
            parsed.Collation = CollationOf(expression, columnCollation);
            var rewritten = ReplaceEmbeddedAggregates(expression, parsed.EmbeddedCalls);
            parsed.ValueOf = ValueReader(rewritten) ?? throw new InvalidOperationException($"Select item is not supported: {expression}");
        }

        return parsed;
    }

    /// <summary>
    /// The collation an expression compares with, as SQLite picks it: the one a trailing <c>COLLATE</c> names, else
    /// the declared collation of a column the expression is, else BINARY.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="columnCollation">The declared collation of a column, by name; <see langword="null"/> for none.</param>
    /// <returns>The collation.</returns>
    internal static CollationType CollationOf(string expression, Func<string, CollationType>? columnCollation)
    {
        expression = expression.Trim();
        var collated = TrailingCollationPattern.Match(expression);
        if (collated.Success)
        {
            return collated.Groups["name"].Value.ToUpperInvariant() switch
            {
                "NOCASE" => CollationType.NoCase,
                "RTRIM" => CollationType.RTrim,
                _ => CollationType.Binary,
            };
        }

        return columnCollation is not null && ColumnReferencePattern.IsMatch(expression)
            ? columnCollation(BareColumn(expression))
            : CollationType.Binary;
    }

    private static bool IsReadable(string expression) =>
        IsAggregateCall(expression, out _, out _) || ValueReader(ReplaceEmbeddedAggregates(expression, [])) is not null;

    /// <summary>Replaces each aggregate call in <paramref name="expression"/> by a placeholder column, outside literals.</summary>
    private static string ReplaceEmbeddedAggregates(string expression, List<(string Placeholder, AggregateSelectItem Call)> calls)
    {
        var builder = new System.Text.StringBuilder(expression.Length);
        int i = 0;
        while (i < expression.Length)
        {
            if (expression[i] == '\'')
            {
                int close = expression.IndexOf('\'', i + 1);
                int end = close < 0 ? expression.Length : close + 1;
                builder.Append(expression, i, end - i);
                i = end;
                continue;
            }

            var match = EmbeddedAggregatePattern.Match(expression, i);
            if (match.Success && match.Index == i)
            {
                int close = ClosingParenthesis(expression, i + match.Length - 1);
                if (close > 0 && IsAggregateCall(expression[i..(close + 1)], out _, out _))
                {
                    var placeholder = $"__aggregate_{calls.Count}";
                    calls.Add((placeholder, Parse(expression[i..(close + 1)])));
                    builder.Append(placeholder);
                    i = close + 1;
                    continue;
                }
            }

            builder.Append(expression[i]);
            i++;
        }

        return builder.ToString();
    }

    private static int ClosingParenthesis(string text, int open)
    {
        int depth = 0;
        int i = open;
        while (i < text.Length)
        {
            if (text[i] == '\'')
            {
                i = text.IndexOf('\'', i + 1);
                if (i < 0)
                {
                    return -1;
                }

                i++;
                continue;
            }

            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')' && --depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Reads <paramref name="text"/> as an aggregate call, or answers <see langword="null"/> when it is not one.</summary>
    /// <param name="text">The text, such as an ORDER BY key.</param>
    /// <returns>The aggregate item, or <see langword="null"/>.</returns>
    public static AggregateSelectItem? TryParseAggregate(string text) =>
        IsAggregateCall(text.Trim(), out _, out _) ? Parse(text.Trim()) : null;

    /// <summary>
    /// Names the items as the aggregate path always has, so a caller reading <c>row["sum"]</c> keeps working: an alias
    /// as written, a column by its bare name, COUNT(*) as <paramref name="countStarName"/> and another aggregate by its
    /// function in lower case. A name already taken (<c>SUM(a), SUM(b)</c>, or <c>MIN(x), MIN(y)</c>) falls back to the
    /// item's text, as SQLite names a column without an alias; it used to overwrite the first. The same aggregate written
    /// again (<c>COUNT(*), COUNT(*)</c>) takes the first one's name with a <c>:1</c>, <c>:2</c> suffix, the rule every
    /// repeated column name follows; it was named <c>cnt</c> the first time and <c>COUNT(*)</c> the second.
    /// </summary>
    /// <param name="items">The select-list items.</param>
    /// <param name="countStarName">The name of an unaliased COUNT(*).</param>
    public static void AssignOutputNames(List<AggregateSelectItem> items, string countStarName)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(static i => i.Alias is not null || i.Aggregate is null))
        {
            item.OutputName = item.Alias ?? (ColumnReferencePattern.IsMatch(item.Expression) ? BareColumn(item.Expression) : item.Expression);
            taken.Add(item.OutputName);
        }

        var firstNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(static i => i.Alias is null && i.Aggregate is not null))
        {
            var spelling = string.Concat(item.Expression.Where(static c => !char.IsWhiteSpace(c)));
            if (firstNames.TryGetValue(spelling, out var first))
            {
                item.OutputName = NextFreeSuffix(first, taken);
            }
            else
            {
                item.OutputName = FirstOutputName(item, countStarName, taken);
                firstNames[spelling] = item.OutputName;
            }

            taken.Add(item.OutputName);
        }
    }

    /// <summary>
    /// The name of the first unaliased aggregate of its spelling: COUNT(*) as <paramref name="countStarName"/>, another
    /// by its function in lower case, or its text when that name is taken.
    /// </summary>
    private static string FirstOutputName(AggregateSelectItem item, string countStarName, HashSet<string> taken)
    {
        var name = item.Aggregate == "COUNT" && item.ValueOf is null ? countStarName : item.Aggregate!.ToLowerInvariant();
        return taken.Add(name) ? name : item.Expression;
    }

    /// <summary>The first of <c>name:1</c>, <c>name:2</c>, … that is not taken.</summary>
    /// <param name="name">The repeated name.</param>
    /// <param name="taken">The names already in use.</param>
    internal static string NextFreeSuffix(string name, IReadOnlySet<string> taken)
    {
        int suffix = 1;
        var candidate = string.Create(CultureInfo.InvariantCulture, $"{name}:{suffix}");
        while (taken.Contains(candidate))
        {
            suffix++;
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name}:{suffix}");
        }

        return candidate;
    }

    /// <summary>The item's value for a group: the aggregate over its rows, or the plain value of its first row.</summary>
    /// <param name="rows">The group's rows.</param>
    /// <returns>The value, or <see cref="DBNull.Value"/> for SQL NULL.</returns>
    public object Evaluate(List<Dictionary<string, object>> rows)
    {
        object? value;
        if (Aggregate is not null)
        {
            value = AggregateValues.Compute(Aggregate, ValueOf, Distinct, rows, Collation);
        }
        else if (EmbeddedCalls.Count > 0)
        {
            var row = rows.Count > 0
                ? new Dictionary<string, object>(rows[0], StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var (placeholder, call) in EmbeddedCalls)
            {
                row[placeholder] = call.Evaluate(rows);
            }

            value = ValueOf!(row);
        }
        else
        {
            value = rows.Count > 0 ? ValueOf!(rows[0]) : null;
        }

        return value ?? DBNull.Value;
    }

    /// <summary>
    /// A reader for <paramref name="text"/> over a row: a column, bare, quoted or qualified (linq2db writes
    /// <c>[g_1].[body]</c>), is read by its bare name; anything else is evaluated by the scalar evaluator.
    /// </summary>
    /// <param name="text">The expression.</param>
    /// <returns>The reader, or <see langword="null"/> when the expression cannot be read.</returns>
    public static Func<Dictionary<string, object>, object?>? ValueReader(string text)
    {
        text = text.Trim();
        if (ColumnReferencePattern.IsMatch(text) && !text.Equals("NULL", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("CURRENT_", StringComparison.OrdinalIgnoreCase))
        {
            var column = BareColumn(text);
            return row => ReadColumn(row, column);
        }

        return SqlScalarExpression.TryParse(text, out var node)
            ? row => SqlScalarExpression.Evaluate(node, row)
            : null;
    }

    private static object? ReadColumn(Dictionary<string, object> row, string column)
    {
        if (row.TryGetValue(column, out var value))
        {
            return value;
        }

        foreach (var (key, candidate) in row)
        {
            if (key.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string BareColumn(string reference)
    {
        var text = reference.Trim();
        int dot = -1;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '[' or '"' or '`')
            {
                var close = text.IndexOf(c == '[' ? ']' : c, i + 1);
                i = (close < 0 ? text.Length : close) + 1;
                continue;
            }

            if (c == '.')
            {
                dot = i;
            }

            i++;
        }

        return text[(dot + 1)..].Trim().Trim('`', '"', '[', ']');
    }

    /// <summary>
    /// Whether <paramref name="text"/> is one aggregate call as a whole: <c>SUM(aid * 2)</c> is, <c>SUM(a) - SUM(b)</c>
    /// is not, and neither is <c>MIN(a, b)</c>, SQLite's scalar function.
    /// </summary>
    private static bool IsAggregateCall(string text, out string function, out string argument)
    {
        function = string.Empty;
        argument = string.Empty;
        var match = AggregateCallPattern.Match(text);
        if (!match.Success || !text.EndsWith(')'))
        {
            return false;
        }

        int open = match.Length - 1;
        int depth = 0;
        int i = open;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '\'')
            {
                i = text.IndexOf('\'', i + 1);
                if (i < 0)
                {
                    return false;
                }

                i++;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0 && i != text.Length - 1)
            {
                return false;
            }

            i++;
        }

        function = match.Groups["function"].Value.ToUpperInvariant();
        argument = text[(open + 1)..^1].Trim();
        return !((function is "MIN" or "MAX") && SqlInPredicate.SplitTopLevelComma(argument).Count > 1);
    }
}

/// <summary>SQLite's rules for the values an aggregate query reads, orders and groups.</summary>
internal static class AggregateValues
{
    /// <summary>Gets SQLite's order: NULL, then numbers by value, then text by code point, then blobs.</summary>
    public static IComparer<object?> Comparer { get; } = Comparer<object?>.Create(Compare);

    /// <summary>
    /// The comparer of one aggregate-query ORDER BY key: SQLite's value order with <paramref name="collation"/> for
    /// text, placing NULL first when <paramref name="nullsFirst"/> and last otherwise. The grouped-query key parser
    /// did not read <c>NULLS FIRST|LAST</c>, so <c>GROUP BY a ORDER BY a NULLS LAST</c> failed as an unsupported term
    /// instead of sorting like SQLite.
    /// </summary>
    /// <param name="collation">The collation text compares with.</param>
    /// <param name="nullsFirst">Whether NULL sorts before the values.</param>
    /// <returns>The comparer.</returns>
    internal static IComparer<object?> OrderComparer(CollationType collation, bool nullsFirst) =>
        Comparer<object?>.Create((left, right) =>
        {
            bool leftNull = left is null or DBNull;
            bool rightNull = right is null or DBNull;
            if (leftNull || rightNull)
            {
                if (leftNull && rightNull)
                {
                    return 0;
                }

                return leftNull == nullsFirst ? -1 : 1;
            }

            return Compare(left, right, collation);
        });

    /// <summary>The key two values share when SQLite counts them as equal: 1 and 1.0 group together, 1 and '1' do not.</summary>
    /// <param name="value">A non-NULL value.</param>
    /// <returns>The key.</returns>
    public static string GroupKey(object value) => GroupKey(value, CollationType.Binary);

    /// <summary>
    /// The key two values share when SQLite counts them as equal under <paramref name="collation"/>: under NOCASE,
    /// 'b' and 'B' share one; under RTRIM, 'a' and 'a '.
    /// </summary>
    /// <param name="value">A non-NULL value.</param>
    /// <param name="collation">The collation text compares with.</param>
    /// <returns>The key.</returns>
    public static string GroupKey(object value, CollationType collation) => value switch
    {
        string text => "s:" + Collated(text, collation),
        byte[] blob => "b:" + Convert.ToBase64String(blob),
        _ when IsNumber(value) => "n:" + ToDouble(value).ToString("R", CultureInfo.InvariantCulture),
        _ => "o:" + Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Computes an aggregate over a group's rows as SQLite does. COUNT is an integer; SUM is an integer when every value
    /// is one and NULL over no value; AVG is a real and NULL over no value; TOTAL is a real and 0.0 over no value; MIN
    /// and MAX keep the value they pick and are NULL over no value. NULLs are skipped, and DISTINCT reads each value once.
    /// The aggregate path used to answer 0 for SUM, AVG, MAX and MIN over no row, and converted every value to decimal.
    /// </summary>
    /// <param name="function">The aggregate, in upper case.</param>
    /// <param name="valueOf">The argument, or <see langword="null"/> for <c>COUNT(*)</c>.</param>
    /// <param name="distinct">Whether each distinct value is read once.</param>
    /// <param name="rows">The group's rows.</param>
    /// <param name="collation">The collation text values compare with, for DISTINCT, MIN and MAX.</param>
    /// <returns>The aggregate, or <see langword="null"/> for SQL NULL.</returns>
    public static object? Compute(
        string function,
        Func<Dictionary<string, object>, object?>? valueOf,
        bool distinct,
        List<Dictionary<string, object>> rows,
        CollationType collation = CollationType.Binary)
    {
        if (valueOf is null)
        {
            return (long)rows.Count;
        }

        var values = rows.Select(valueOf).Where(static v => v is not null and not DBNull).Select(static v => v!).ToList();
        if (distinct)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            values = [.. values.Where(v => seen.Add(GroupKey(v, collation)))];
        }

        switch (function)
        {
            case "COUNT":
                return (long)values.Count;
            case "MIN":
                return values.Count == 0 ? null : values.Aggregate((left, right) => Compare(left, right, collation) <= 0 ? left : right);
            case "MAX":
                return values.Count == 0 ? null : values.Aggregate((left, right) => Compare(left, right, collation) >= 0 ? left : right);
            case "TOTAL":
                return values.Sum(ToDouble);
            case "SUM":
                if (values.Count == 0)
                {
                    return null;
                }

                if (values.TrueForAll(IsIntegerSumOperand))
                {
                    return values.Sum(static v => v is string s
                        ? long.Parse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
                        : Convert.ToInt64(v, CultureInfo.InvariantCulture));
                }

                // A DECIMAL column keeps its precision, as the aggregate path summed in decimal before. Keep each arm
                // boxed as its own type: a ternary with decimal and double unified to double and lost the integer type.
                if (values.TrueForAll(static v => IsInteger(v) || v is decimal))
                {
                    return (object)values.Sum(static v => Convert.ToDecimal(v, CultureInfo.InvariantCulture));
                }

                return values.Sum(ToDouble);
            case "AVG":
                // SQLite's avg() is always a real, over a decimal column too.
                return values.Count == 0 ? null : values.Average(ToDouble);
            default:
                throw new NotSupportedException($"Aggregate function '{function}' is not supported.");
        }
    }

    /// <summary>
    /// Text as <paramref name="collation"/> compares it: NOCASE folds the ASCII letters only (SQLite's NOCASE), RTRIM
    /// drops trailing spaces.
    /// </summary>
    internal static string Collated(string text, CollationType collation) => collation switch
    {
        CollationType.NoCase => string.Create(text.Length, text, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                span[i] = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
            }
        }),
        CollationType.RTrim => text.TrimEnd(' '),
        CollationType.UnicodeCaseInsensitive => text.ToUpperInvariant(),
        _ => text,
    };

    /// <summary>Compares two values in SQLite's order, text with <paramref name="collation"/>.</summary>
    internal static int Compare(object? left, object? right, CollationType collation) =>
        collation != CollationType.Binary && left is string leftText && right is string rightText
            ? string.CompareOrdinal(Collated(leftText, collation), Collated(rightText, collation))
            : Compare(left, right);

    private static int Compare(object? left, object? right)
    {
        int leftClass = TypeOrder(left);
        int rightClass = TypeOrder(right);
        if (leftClass != rightClass)
        {
            return leftClass.CompareTo(rightClass);
        }

        return leftClass switch
        {
            0 => 0,
            1 => ToDouble(left!).CompareTo(ToDouble(right!)),
            2 when left is string l && right is string r => string.CompareOrdinal(l, r),
            3 => ((byte[])left!).AsSpan().SequenceCompareTo((byte[])right!),
            _ when left is IComparable comparable && left.GetType() == right!.GetType() => comparable.CompareTo(right),
            _ => string.CompareOrdinal(
                Convert.ToString(left, CultureInfo.InvariantCulture),
                Convert.ToString(right, CultureInfo.InvariantCulture)),
        };
    }

    private static int TypeOrder(object? value) => value switch
    {
        null or DBNull => 0,
        byte[] => 3,
        _ when IsNumber(value) => 1,
        _ => 2,
    };

    private static bool IsNumber(object value) =>
        value is int or long or short or byte or sbyte or uint or ulong or ushort or double or float or decimal;

    private static bool IsInteger(object value) =>
        value is int or long or short or byte or sbyte or uint or ulong or ushort;

    /// <summary>
    /// Whether a SUM operand contributes to an integer result: an integer value, or text that parses fully as a signed
    /// integer (SQLite's numeric affinity: <c>'2'</c> is an integer, while <c>'2.0'</c>, <c>'2e0'</c> and <c>'12abc'</c>
    /// are reals).
    /// </summary>
    private static bool IsIntegerSumOperand(object value) =>
        IsInteger(value) ||
        (value is decimal m && SqlScalarExpression.IsIntegralDecimal(m, out _)) ||
        (value is string text && long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _));

    // SQLite coerces a non-numeric value by its longest numeric prefix: text '12abc' is 12, 'abc' is 0 and blob
    // X'3132' is 12 (the shared evaluator's conversion). double.TryParse read the whole string, so '12abc' summed as 0.
    private static double ToDouble(object value) => value switch
    {
        bool flag => flag ? 1 : 0,
        _ when IsNumber(value) => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        _ => SqlScalarExpression.ToReal(value),
    };
}
