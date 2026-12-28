// <copyright file="AstExecutor.Window.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// AstExecutor - window functions, as SQLite evaluates them. A SELECT's window functions are computed after its WHERE
/// (and after its GROUP BY and HAVING, over the groups), before its ORDER BY, DISTINCT and LIMIT. Each is computed over
/// its partition sorted by its window's ORDER BY; rows that sort equal are peers. A frame-based function (an aggregate,
/// FIRST_VALUE, LAST_VALUE, NTH_VALUE) reads the rows of the current row's frame, which by default runs from the
/// partition's start to the current row's last peer, or over the whole partition when the window has no ORDER BY.
/// </summary>
internal sealed partial class AstExecutor
{
    /// <summary>Each window call's value for each row (or group) of the SELECT being evaluated, by reference.</summary>
    private readonly Dictionary<WindowFunctionNode, Dictionary<Dictionary<string, object>, object?>> _windowValues = [];

    /// <summary>
    /// Computes the window functions of a SELECT without grouping over its rows. Returns the rows to sort and project:
    /// copies, with each aliased window item's value under its alias, so ORDER BY rn reads it.
    /// </summary>
    /// <param name="rows">The rows the WHERE kept.</param>
    /// <param name="select">The statement.</param>
    /// <returns><paramref name="rows"/>, or copies of them that carry the window items' aliases.</returns>
    private List<Dictionary<string, object>> ApplyWindowFunctions(List<Dictionary<string, object>> rows, SelectNode select)
    {
        var calls = WindowCalls(select.Columns);
        if (calls.Count == 0)
        {
            return rows;
        }

        var copies = rows.ConvertAll(static row => new Dictionary<string, object>(row, row.Comparer));
        ComputeWindows(calls, copies, select, (index, expression) => EvaluateExpression(expression, copies[index]));

        foreach (var column in select.Columns.Where(static c => c.Alias is not null && c.Expression is not null && HasWindowCall(c.Expression)))
        {
            foreach (var row in copies.Where(row => !SqlParser.RowHasKey(row, column.Alias!)))
            {
                row[column.Alias!] = EvaluateExpression(column.Expression!, row)!;
            }
        }

        return copies;
    }

    /// <summary>
    /// Computes the window functions of a grouping SELECT over its groups (after HAVING), and writes each window item's
    /// value into the group's output. An expression inside a window (ORDER BY COUNT(*) DESC) is evaluated over the group.
    /// </summary>
    /// <param name="groups">The groups HAVING kept, with their outputs.</param>
    /// <param name="select">The statement.</param>
    /// <param name="outputNames">The output name of each select item.</param>
    private void ApplyGroupWindowFunctions(
        List<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows)> groups,
        SelectNode select,
        List<string> outputNames)
    {
        var calls = WindowCalls(select.Columns);
        if (calls.Count == 0)
        {
            return;
        }

        var lookups = groups.ConvertAll(static g => GroupLookup(g.Output, g.Rows));
        object? InGroup(int index, ExpressionNode expression) =>
            InAggregateGroup(groups[index].Rows, () => EvaluateExpression(expression, lookups[index]));

        ComputeWindows(calls, lookups, select, InGroup);
        for (int i = 0; i < select.Columns.Count; i++)
        {
            if (select.Columns[i].Expression is { } expression && HasWindowCall(expression))
            {
                for (int g = 0; g < groups.Count; g++)
                {
                    groups[g].Output[outputNames[i]] = InGroup(g, expression)!;
                }
            }
        }
    }

    /// <summary>
    /// Declares a grouping SELECT's window calls before its groups are projected: a window item has no value until the
    /// groups are known (<see cref="ApplyGroupWindowFunctions"/>), and is NULL until then rather than a misuse.
    /// </summary>
    private void DeclareWindowCalls(SelectNode select)
    {
        foreach (var call in WindowCalls(select.Columns))
        {
            _windowValues[call] = new Dictionary<Dictionary<string, object>, object?>(ReferenceEqualityComparer.Instance);
        }
    }

    /// <summary>Evaluates <paramref name="evaluate"/> with each aggregate call it meets computed over <paramref name="group"/>.</summary>
    private object? InAggregateGroup(List<Dictionary<string, object>> group, Func<object?> evaluate)
    {
        var previous = _aggregateGroup;
        _aggregateGroup = group;
        try
        {
            return evaluate();
        }
        finally
        {
            _aggregateGroup = previous;
        }
    }

    /// <summary>
    /// A window call's value for a row of the SELECT being evaluated. A window function outside the select list (in a
    /// WHERE, a GROUP BY or a HAVING) is refused, as SQLite refuses it.
    /// </summary>
    private object? WindowValue(WindowFunctionNode node, Dictionary<string, object> row)
    {
        if (_windowValues.TryGetValue(node, out var values) && values.TryGetValue(row, out var value))
        {
            return value;
        }

        return _windowValues.ContainsKey(node)
            ? null
            : throw new InvalidOperationException($"misuse of window function {node.Call.FunctionName}()");
    }

    /// <summary>The window calls of the select list, each once, outermost first.</summary>
    private static List<WindowFunctionNode> WindowCalls(IEnumerable<ColumnNode> columns)
    {
        var calls = new List<WindowFunctionNode>();
        foreach (var column in columns)
        {
            CollectWindowCalls(column.Expression, calls);
        }

        return calls;
    }

    /// <summary>Whether <paramref name="expression"/> holds a window call.</summary>
    private static bool HasWindowCall(ExpressionNode expression)
    {
        var calls = new List<WindowFunctionNode>();
        CollectWindowCalls(expression, calls);
        return calls.Count > 0;
    }

    private static void CollectWindowCalls(ExpressionNode? expression, List<WindowFunctionNode> calls)
    {
        if (expression is WindowFunctionNode window)
        {
            calls.Add(window);
            return;
        }

        foreach (var child in WindowSearchChildren(expression))
        {
            CollectWindowCalls(child, calls);
        }
    }

    /// <summary>The operands of an expression, outside any subquery.</summary>
    private static IEnumerable<ExpressionNode?> WindowSearchChildren(ExpressionNode? expression) => expression switch
    {
        FunctionCallNode call => call.Arguments,
        BinaryExpressionNode binary => [binary.Left, binary.Right],
        CaseExpressionNode caseExpression =>
            [caseExpression.Operand, .. caseExpression.Whens.SelectMany(static w => new[] { w.Condition, w.Result }), caseExpression.Else],
        InExpressionNode inExpression => [inExpression.Expression, .. inExpression.Values],
        _ => [],
    };

    /// <summary>
    /// Computes each window call over <paramref name="rows"/> and records its value for each row, by reference.
    /// </summary>
    /// <param name="calls">The window calls.</param>
    /// <param name="rows">The rows (or the groups' lookups), in the order <paramref name="evaluate"/> indexes them.</param>
    /// <param name="select">The statement, whose WINDOW clause names windows.</param>
    /// <param name="evaluate">Evaluates an expression for the row at an index.</param>
    private void ComputeWindows(
        List<WindowFunctionNode> calls,
        List<Dictionary<string, object>> rows,
        SelectNode select,
        Func<int, ExpressionNode, object?> evaluate)
    {
        foreach (var call in calls)
        {
            var window = ResolveWindow(call.Window, select.Windows);
            var values = EvaluateWindowCall(call, window, rows.Count, evaluate);
            var byRow = new Dictionary<Dictionary<string, object>, object?>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < rows.Count; i++)
            {
                byRow[rows[i]] = values[i];
            }

            _windowValues[call] = byRow;
        }
    }

    /// <summary>
    /// The window a call reads: its own definition over the named window it extends (<c>OVER w</c>,
    /// <c>OVER (w ORDER BY …)</c>), as SQLite combines them.
    /// </summary>
    private static WindowSpecification ResolveWindow(WindowSpecification window, Dictionary<string, WindowSpecification> named)
    {
        if (window.BaseName is null)
        {
            return window;
        }

        if (!named.TryGetValue(window.BaseName, out var baseWindow))
        {
            throw new InvalidOperationException($"no such window: {window.BaseName}");
        }

        baseWindow = ResolveWindow(baseWindow, named);
        return new WindowSpecification
        {
            PartitionBy = window.PartitionBy.Count > 0 ? window.PartitionBy : baseWindow.PartitionBy,
            OrderBy = window.OrderBy.Count > 0 ? window.OrderBy : baseWindow.OrderBy,
            Frame = window.Frame ?? baseWindow.Frame,
        };
    }

    /// <summary>Evaluates one window call for each of <paramref name="count"/> rows.</summary>
    private static object?[] EvaluateWindowCall(
        WindowFunctionNode call,
        WindowSpecification window,
        int count,
        Func<int, ExpressionNode, object?> evaluate)
    {
        var function = call.Call.FunctionName.ToUpperInvariant();
        if (call.Call.IsDistinct)
        {
            throw new InvalidOperationException("DISTINCT is not supported for window functions");
        }

        var results = new object?[count];
        foreach (var partition in Partitions(window, count, evaluate))
        {
            for (int position = 0; position < partition.Count; position++)
            {
                results[partition.Items[position]] = EvaluateInPartition(function, call, partition, position, evaluate);
            }
        }

        return results;
    }

    /// <summary>Splits the rows into the window's partitions, each sorted by the window's ORDER BY (stably).</summary>
    private static List<WindowPartition> Partitions(WindowSpecification window, int count, Func<int, ExpressionNode, object?> evaluate)
    {
        var byKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var order = new List<List<int>>();
        for (int i = 0; i < count; i++)
        {
            var key = string.Join('\u0001', window.PartitionBy.Select(e => PartitionKey(evaluate(i, e))));
            if (!byKey.TryGetValue(key, out var members))
            {
                byKey[key] = members = [];
                order.Add(members);
            }

            members.Add(i);
        }

        return order.ConvertAll(members => new WindowPartition(members, window, evaluate));
    }

    private static string PartitionKey(object? value) =>
        value is null or DBNull ? "\u0000" : AggregateValues.GroupKey(value);

    /// <summary>Evaluates a window function for the row at <paramref name="position"/> of its sorted partition.</summary>
    private static object? EvaluateInPartition(
        string function,
        WindowFunctionNode call,
        WindowPartition partition,
        int position,
        Func<int, ExpressionNode, object?> evaluate) => function switch
        {
            "ROW_NUMBER" => (long)(position + 1),
            "RANK" => (long)(partition.GroupStart(position) + 1),
            "DENSE_RANK" => (long)(partition.Group[position] + 1),
            "PERCENT_RANK" => partition.Count > 1 ? partition.GroupStart(position) / (double)(partition.Count - 1) : 0.0,
            "CUME_DIST" => (partition.GroupEnd(position) + 1) / (double)partition.Count,
            "NTILE" => Ntile(call, partition, position, evaluate),
            "LAG" => Offset(call, partition, position, -1, evaluate),
            "LEAD" => Offset(call, partition, position, 1, evaluate),
            "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE" => FrameValue(function, call, partition, position, evaluate),
            "COUNT" or "SUM" or "AVG" or "MIN" or "MAX" or "TOTAL" or "GROUP_CONCAT" or "STRING_AGG" =>
                FrameAggregate(function, call, partition, position, evaluate),
            _ => throw new InvalidOperationException($"{call.Call.FunctionName}() may not be used as a window function"),
        };

    /// <summary>NTILE(n): the row's bucket of n, the first buckets one row larger when the rows do not divide evenly.</summary>
    private static long Ntile(WindowFunctionNode call, WindowPartition partition, int position, Func<int, ExpressionNode, object?> evaluate)
    {
        var buckets = call.Call.Arguments.Count == 1
            ? WholeNumber(evaluate(partition.Items[position], call.Call.Arguments[0]))
            : null;
        if (buckets is not > 0)
        {
            throw new InvalidOperationException("argument of ntile must be a positive integer");
        }

        long size = partition.Count / buckets.Value;
        long larger = partition.Count % buckets.Value;
        long inLarger = larger * (size + 1);
        return position < inLarger
            ? (position / (size + 1)) + 1
            : larger + ((position - inLarger) / size) + 1;
    }

    /// <summary>LAG(x, n, default) and LEAD(x, n, default): x at n rows before or after, else the default (or NULL).</summary>
    private static object? Offset(
        WindowFunctionNode call,
        WindowPartition partition,
        int position,
        int direction,
        Func<int, ExpressionNode, object?> evaluate)
    {
        var arguments = call.Call.Arguments;
        if (arguments.Count is < 1 or > 3)
        {
            throw new InvalidOperationException($"wrong number of arguments to function {call.Call.FunctionName.ToLowerInvariant()}()");
        }

        int current = partition.Items[position];
        long offset = arguments.Count > 1 ? WholeNumber(evaluate(current, arguments[1])) ?? 0 : 1;
        long target = position + (direction * offset);
        if (target >= 0 && target < partition.Count)
        {
            return evaluate(partition.Items[(int)target], arguments[0]);
        }

        return arguments.Count > 2 ? evaluate(current, arguments[2]) : null;
    }

    /// <summary>FIRST_VALUE(x), LAST_VALUE(x) and NTH_VALUE(x, n) over the row's frame, NULL when the frame has no such row.</summary>
    private static object? FrameValue(
        string function,
        WindowFunctionNode call,
        WindowPartition partition,
        int position,
        Func<int, ExpressionNode, object?> evaluate)
    {
        var arguments = call.Call.Arguments;
        var frame = partition.Frame(position, evaluate);
        int index = function switch
        {
            "FIRST_VALUE" => 0,
            "LAST_VALUE" => frame.Count - 1,
            _ => NthIndex(arguments, partition.Items[position], evaluate),
        };

        return index >= 0 && index < frame.Count ? evaluate(partition.Items[frame[index]], arguments[0]) : null;
    }

    private static int NthIndex(List<ExpressionNode> arguments, int current, Func<int, ExpressionNode, object?> evaluate)
    {
        var n = arguments.Count == 2 ? WholeNumber(evaluate(current, arguments[1])) : null;
        return n is > 0 and <= int.MaxValue
            ? (int)n.Value - 1
            : throw new InvalidOperationException("second argument to nth_value must be a positive integer");
    }

    /// <summary>An aggregate over the row's frame: its argument over the frame's rows that pass the FILTER.</summary>
    private static object? FrameAggregate(
        string function,
        WindowFunctionNode call,
        WindowPartition partition,
        int position,
        Func<int, ExpressionNode, object?> evaluate)
    {
        var arguments = call.Call.Arguments;
        var argument = arguments.Count > 0 && arguments[0] is not ColumnReferenceNode { ColumnName: "*" } ? arguments[0] : null;
        var members = partition.Frame(position, evaluate)
            .Select(index => partition.Items[index])
            .Where(member => call.Filter is null || IsTruthy(evaluate(member, call.Filter)))
            .ToList();

        // `group_concat(v ORDER BY k) OVER (…)` (SQLite 3.44, issue #949): the frame's rows are sorted by the call's own
        // ORDER BY before the aggregate reads them.
        if (call.Call.OrderBy is { Count: > 0 } callOrderBy)
        {
            members = OrderFrameMembers(members, callOrderBy, evaluate);
        }

        var rows = members
            .Select(member => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["v"] = argument is null ? 1L : evaluate(member, argument) ?? DBNull.Value,
            })
            .ToList();

        var separator = arguments.Count > 1 ? Convert.ToString(evaluate(partition.Items[position], arguments[1]), CultureInfo.InvariantCulture) : null;
        return EvaluateAggregate(function, argument is null ? null : static row => row["v"], distinct: false, separator, rows);
    }

    /// <summary>
    /// Sorts a window frame's row indexes by the aggregate call's own <c>ORDER BY</c> keys (issue #949), the clause
    /// SQLite 3.44 allows inside an aggregate call: <c>group_concat(v, ',' ORDER BY k DESC) OVER (…)</c>.
    /// </summary>
    /// <param name="members">The frame's row indexes, in window order.</param>
    /// <param name="orderBy">The call's key list.</param>
    /// <param name="evaluate">Reads one expression from one row index.</param>
    /// <returns>The row indexes sorted by the keys.</returns>
    private static List<int> OrderFrameMembers(
        List<int> members,
        IReadOnlyList<OrderByItem> orderBy,
        Func<int, ExpressionNode, object?> evaluate)
    {
        IOrderedEnumerable<int>? ordered = null;
        foreach (var item in orderBy)
        {
            ExpressionNode? keyExpression = item.Node ?? item.Column;
            Func<int, object?> key = keyExpression is null ? static _ => null : member => evaluate(member, keyExpression);
            var comparer = OrderItemComparer(item);
            ordered = ordered is null
                ? (item.IsAscending ? members.OrderBy(key, comparer) : members.OrderByDescending(key, comparer))
                : (item.IsAscending ? ordered.ThenBy(key, comparer) : ordered.ThenByDescending(key, comparer));
        }

        return ordered is null ? members : [.. ordered];
    }

    /// <summary>A whole number from a value, or null when it is not one.</summary>
    private static long? WholeNumber(object? value) => value switch
    {
        int i => i,
        long l => l,
        double d when Math.Abs(d % 1) < double.Epsilon => (long)d,
        decimal m when m % 1 == 0 => (long)m,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    /// <summary>
    /// One partition of a window, sorted by the window's ORDER BY, with its peer groups: rows that sort equal share a
    /// group, numbered from 0. Without an ORDER BY every row is a peer of every other.
    /// </summary>
    private sealed class WindowPartition
    {
        private readonly WindowSpecification _window;
        private readonly object?[][] _keys;
        private readonly int[] _groupStart;
        private readonly int[] _groupEnd;

        public WindowPartition(List<int> members, WindowSpecification window, Func<int, ExpressionNode, object?> evaluate)
        {
            _window = window;
            var keys = members.ToDictionary(static m => m, m => window.OrderBy.Select(term => evaluate(m, term.Expression)).ToArray());
            var sorted = members.OrderBy(static m => m, Comparer<int>.Create((x, y) => CompareKeys(window.OrderBy, keys[x], keys[y]))).ToList();
            Items = [.. sorted];
            _keys = [.. sorted.Select(m => keys[m])];
            Group = new int[Items.Length];
            var starts = new List<int> { 0 };
            for (int i = 1; i < Items.Length; i++)
            {
                bool peer = CompareKeys(window.OrderBy, _keys[i - 1], _keys[i]) == 0;
                Group[i] = peer ? Group[i - 1] : Group[i - 1] + 1;
                if (!peer)
                {
                    starts.Add(i);
                }
            }

            _groupStart = [.. starts];
            _groupEnd = [.. starts.Skip(1).Select(static s => s - 1), Items.Length - 1];
        }

        /// <summary>Gets the rows' indexes, sorted.</summary>
        public int[] Items { get; }

        /// <summary>Gets each sorted row's peer group.</summary>
        public int[] Group { get; }

        /// <summary>Gets the number of rows.</summary>
        public int Count => Items.Length;

        /// <summary>The position of the first peer of the row at <paramref name="position"/>.</summary>
        public int GroupStart(int position) => _groupStart[Group[position]];

        /// <summary>The position of the last peer of the row at <paramref name="position"/>.</summary>
        public int GroupEnd(int position) => _groupEnd[Group[position]];

        /// <summary>The positions in the frame of the row at <paramref name="position"/>, in order, after EXCLUDE.</summary>
        public List<int> Frame(int position, Func<int, ExpressionNode, object?> evaluate)
        {
            var frame = _window.Frame;
            int start = 0;
            int end = _window.OrderBy.Count == 0 ? Count - 1 : GroupEnd(position);
            if (frame is not null)
            {
                start = Bound(frame, frame.Start, isStart: true, position, evaluate);
                end = Bound(frame, frame.End, isStart: false, position, evaluate);
            }

            var positions = new List<int>();
            for (int p = Math.Max(start, 0); p <= Math.Min(end, Count - 1); p++)
            {
                if (!Excluded(frame?.Exclusion ?? WindowFrameExclusion.NoOthers, position, p))
                {
                    positions.Add(p);
                }
            }

            return positions;
        }

        private bool Excluded(WindowFrameExclusion exclusion, int current, int candidate) => exclusion switch
        {
            WindowFrameExclusion.CurrentRow => candidate == current,
            WindowFrameExclusion.Group => Group[candidate] == Group[current],
            WindowFrameExclusion.Ties => candidate != current && Group[candidate] == Group[current],
            _ => false,
        };

        /// <summary>The position a frame bound stands for, for the row at <paramref name="position"/>.</summary>
        private int Bound(WindowFrame frame, WindowFrameBound bound, bool isStart, int position, Func<int, ExpressionNode, object?> evaluate) =>
            bound.Kind switch
            {
                WindowFrameBoundKind.UnboundedPreceding => isStart ? 0 : -1,
                WindowFrameBoundKind.UnboundedFollowing => isStart ? Count : Count - 1,
                WindowFrameBoundKind.CurrentRow => CurrentRowBound(frame.Unit, isStart, position),
                _ => OffsetBound(frame.Unit, bound, isStart, position, evaluate),
            };

        /// <summary>CURRENT ROW: the row itself in ROWS, its first or last peer in RANGE and GROUPS.</summary>
        private int CurrentRowBound(WindowFrameUnit unit, bool isStart, int position)
        {
            if (unit == WindowFrameUnit.Rows)
            {
                return position;
            }

            return isStart ? GroupStart(position) : GroupEnd(position);
        }

        /// <summary><c>n PRECEDING</c> or <c>n FOLLOWING</c>, counted in the frame's unit.</summary>
        private int OffsetBound(WindowFrameUnit unit, WindowFrameBound bound, bool isStart, int position, Func<int, ExpressionNode, object?> evaluate)
        {
            var offset = Numeric(evaluate(Items[position], bound.Offset!));
            if (offset is not >= 0)
            {
                var kind = unit == WindowFrameUnit.Range ? "number" : "integer";
                throw new InvalidOperationException($"frame {(isStart ? "starting" : "ending")} offset must be a non-negative {kind}");
            }

            double signed = bound.Kind == WindowFrameBoundKind.Preceding ? -offset.Value : offset.Value;
            return unit switch
            {
                WindowFrameUnit.Rows => (int)Math.Clamp(position + signed, -1, Count),
                WindowFrameUnit.Groups => GroupsBound((int)signed, isStart, position),
                _ => RangeBound(signed, isStart, position),
            };
        }

        private int GroupsBound(int signed, bool isStart, int position)
        {
            int group = Group[position] + signed;
            if (group < 0)
            {
                return isStart ? 0 : -1;
            }

            if (group >= _groupStart.Length)
            {
                return isStart ? Count : Count - 1;
            }

            return isStart ? _groupStart[group] : _groupEnd[group];
        }

        /// <summary>
        /// A RANGE bound with an offset: the first (or last) row whose ORDER BY key is within the offset of the current
        /// row's, in the key's direction. The window must have one ORDER BY term, a number. A row with a NULL key has its
        /// NULL peers as its frame.
        /// </summary>
        private int RangeBound(double signed, bool isStart, int position)
        {
            if (_window.OrderBy.Count != 1)
            {
                throw new InvalidOperationException("RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression");
            }

            var current = Numeric(_keys[position][0]);
            if (current is null)
            {
                return isStart ? GroupStart(position) : GroupEnd(position);
            }

            double direction = _window.OrderBy[0].Ascending ? 1 : -1;
            double limit = (direction * current.Value) + signed;
            return isStart ? FirstAtOrAbove(direction, limit) : LastAtOrBelow(direction, limit);
        }

        /// <summary>The first position whose key, times <paramref name="direction"/>, is at least <paramref name="limit"/>.</summary>
        private int FirstAtOrAbove(double direction, double limit)
        {
            for (int p = 0; p < Count; p++)
            {
                if (Numeric(_keys[p][0]) is { } key && direction * key >= limit)
                {
                    return p;
                }
            }

            return Count;
        }

        /// <summary>The last position whose key, times <paramref name="direction"/>, is at most <paramref name="limit"/>.</summary>
        private int LastAtOrBelow(double direction, double limit)
        {
            for (int p = Count - 1; p >= 0; p--)
            {
                if (Numeric(_keys[p][0]) is { } key && direction * key <= limit)
                {
                    return p;
                }
            }

            return -1;
        }

        private static double? Numeric(object? value) => value switch
        {
            null or DBNull or string => null,
            IConvertible convertible => convertible.ToDouble(CultureInfo.InvariantCulture),
            _ => null,
        };

        /// <summary>Compares two rows' ORDER BY keys, term by term, with each term's direction and NULLS FIRST or LAST.</summary>
        private static int CompareKeys(List<WindowOrderTerm> terms, object?[] left, object?[] right)
        {
            for (int t = 0; t < terms.Count; t++)
            {
                int comparison = CompareTerm(terms[t], left[t], right[t]);
                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return 0;
        }

        private static int CompareTerm(WindowOrderTerm term, object? left, object? right)
        {
            bool leftNull = left is null or DBNull;
            bool rightNull = right is null or DBNull;
            if (leftNull || rightNull)
            {
                if (leftNull && rightNull)
                {
                    return 0;
                }

                bool nullsFirst = term.NullsFirst ?? term.Ascending;
                return leftNull == nullsFirst ? -1 : 1;
            }

            int comparison = CompareValues(left, right);
            return term.Ascending ? comparison : -comparison;
        }
    }
}
