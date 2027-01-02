// <copyright file="AstExecutor.EqualityIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Globalization;
using System.Linq;

/// <summary>
/// AstExecutor partial: equalities answered by hashing instead of by comparing every pair of rows. A join hashes its
/// right side on <c>left.x = right.y</c>; a correlated subquery over joined or derived sources reads those sources once
/// per statement and looks its rows up by <c>inner.y = outer.x</c>. Each only narrows the rows compared: the whole ON or
/// WHERE condition still decides, in the rows' own order. A tool that reads a catalog's column types this way joined
/// three tables again for every column it listed.
/// </summary>
internal sealed partial class AstExecutor
{
    /// <summary>Below this many right rows a join compares them all: building an index costs more than it saves.</summary>
    private const int MinimumIndexedJoinRows = 8;

    private static readonly List<int> NoPositions = [];

    /// <summary>The sources each correlated subquery reads once, by its SELECT node; null when it has none that qualify.</summary>
    private readonly Dictionary<SelectNode, StandaloneSources?> _standaloneSources = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many join sides were hashed (monitoring; the tests prove it without depending on a timing).</summary>
    internal long HashedJoins { get; private set; }

    /// <summary>How many correlated evaluations read their joined or derived sources from the statement's first read.</summary>
    internal long StandaloneSourceReuses { get; private set; }

    /// <summary>
    /// The positions of rows by one column's value. Only text and whole numbers are indexed, each column as one of the
    /// two, as a comparison across kinds (<c>1.50</c> with <c>'1.5'</c>) has rules a hash key can't follow. Text is keyed
    /// in upper case, which finds at least the rows a binary or a case-insensitive comparison does.
    /// </summary>
    private sealed class EqualityIndex
    {
        private readonly Dictionary<object, List<int>> _positions = [];
        private bool? _isText;

        /// <summary>Indexes <paramref name="rows"/>, or returns null when a value is of a kind that is not indexed.</summary>
        public static EqualityIndex? Build(List<Dictionary<string, object>> rows, Func<Dictionary<string, object>, object?> valueOf)
        {
            var index = new EqualityIndex();
            for (int i = 0; i < rows.Count; i++)
            {
                var value = valueOf(rows[i]);
                if (value is null or DBNull)
                {
                    continue; // = is never true of NULL
                }

                if (KeyOf(value) is not { } key || (index._isText ??= key is string) != key is string)
                {
                    return null;
                }

                if (!index._positions.TryGetValue(key, out var positions))
                {
                    index._positions[key] = positions = [];
                }

                positions.Add(i);
            }

            return index;
        }

        /// <summary>The rows that may equal <paramref name="value"/>, in order, or null when the index can't tell.</summary>
        public List<int>? Find(object? value)
        {
            if (value is null or DBNull || _isText is null)
            {
                return NoPositions;
            }

            return KeyOf(value) is { } key && key is string == _isText ? _positions.GetValueOrDefault(key, NoPositions) : null;
        }

        private static object? KeyOf(object value) => value switch
        {
            string text => text.ToUpperInvariant(),
            long or int or short or sbyte or byte or ushort or uint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    /// <summary>A correlated subquery's source rows, read once, with an index for each equality with the enclosing row.</summary>
    private sealed record StandaloneSources(
        List<Dictionary<string, object>> Rows, List<(EqualityIndex Index, ColumnReferenceNode Outer)> Lookups);

    /// <summary>
    /// Filters a correlated subquery whose FROM reads nothing of the enclosing row: its joins and derived tables are
    /// read for the first row and kept for the rest. Returns false (the caller reads them for this row) when they may
    /// depend on it. A subquery over a single table has its own plan (<see cref="TryFilterByAutoIndex"/>).
    /// </summary>
    private bool TryFilterStandaloneSources(
        SelectNode query, ExpressionNode condition, Dictionary<string, object> outerRow, out List<Dictionary<string, object>> rows)
    {
        if (!_standaloneSources.TryGetValue(query, out var sources))
        {
            sources = ReadStandaloneSources(query, condition);
            _standaloneSources[query] = sources;
        }

        if (sources is null)
        {
            rows = [];
            return false;
        }

        List<int>? fewest = null;
        foreach (var (index, outer) in sources.Lookups)
        {
            if (index.Find(GetValue(outerRow, outer)) is { } found && (fewest is null || found.Count < fewest.Count))
            {
                fewest = found;
            }
        }

        StandaloneSourceReuses++;
        rows = FilterByWhere(fewest is null ? sources.Rows : fewest.ConvertAll(at => sources.Rows[at]), condition, query.From, outerRow);
        return true;
    }

    private StandaloneSources? ReadStandaloneSources(SelectNode query, ExpressionNode condition)
    {
        if (query.GraphRag is not null || query.From is not { } from || StandaloneScope(from) is not { } scope)
        {
            return null;
        }

        var rows = ResolveSourceRows(from, query.Columns, outerRow: null);
        var lookups = new List<(EqualityIndex, ColumnReferenceNode)>();
        foreach (var (left, right) in ColumnEqualities(condition))
        {
            var (inner, outer) = IsQualifiedBy(left, scope.Names) ? (left, right) : (right, left);
            if (IsQualifiedBy(inner, scope.Names) && IsOuterColumn(outer, scope) &&
                EqualityIndex.Build(rows, row => GetValue(row, inner)) is { } index)
            {
                lookups.Add((index, outer));
            }
        }

        return new StandaloneSources(rows, lookups);
    }

    /// <summary>
    /// The names and columns of a FROM whose every source, join condition and derived table reads only its own sources,
    /// or null when one may read an enclosing row or is of a kind not known here.
    /// </summary>
    private InnerScope? StandaloneScope(FromNode from)
    {
        var scope = new InnerScope();
        foreach (var source in from.Joins.Select(static join => join.Table).Prepend(from))
        {
            if (!AddStandaloneSource(source, scope))
            {
                return null;
            }
        }

        return from.Joins.TrueForAll(join => !join.IsLateral && scope.Covers(join.OnCondition)) ? scope : null;
    }

    private bool AddStandaloneSource(FromNode source, InnerScope scope)
    {
        if (source.CompoundSubquery is not null || source.WithSubquery is not null || source.JsonTableFunction is not null)
        {
            return false;
        }

        if (source.Subquery is null && source.ValuesSubquery is null)
        {
            // A CTE's rows are not fixed for the statement: a recursive one's change at each step, and one written in a
            // correlated subquery is evaluated again for each enclosing row.
            return !_commonTables.ContainsKey(source.TableName) && AddSourceColumns(source.TableName, scope.Columns) &&
                scope.Names.Add(string.IsNullOrEmpty(source.Alias) ? source.TableName : source.Alias);
        }

        var columns = DeclaredDerivedColumns(source);
        if (string.IsNullOrEmpty(source.Alias) || columns.Count == 0 ||
            (source.Subquery is { } subquery && !IsStandalone(subquery)) ||
            (source.ValuesSubquery is { } values && !values.Rows.TrueForAll(static row => row.TrueForAll(static value => value is LiteralNode))))
        {
            return false;
        }

        scope.Columns.UnionWith(columns);
        return scope.Names.Add(source.Alias);
    }

    /// <summary>Whether a derived table's query is a plain SELECT over standalone sources.</summary>
    private bool IsStandalone(SelectNode query) =>
        query.GraphRag is null && query.GroupBy is null && query.Having is null && query.OrderBy is null &&
        query.From is { } from && StandaloneScope(from) is { } scope && scope.Covers(query.Where?.Condition) &&
        query.Columns.TrueForAll(column => column.Expression is null && !IsAggregateItem(column) &&
            scope.Covers(new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name }));

    /// <summary>The <c>column = column</c> comparisons that must hold for <paramref name="condition"/> to.</summary>
    private IEnumerable<(ColumnReferenceNode Left, ColumnReferenceNode Right)> ColumnEqualities(ExpressionNode condition)
    {
        foreach (var conjunct in AndConjuncts(condition))
        {
            if (conjunct is BinaryExpressionNode { Operator: "=" or "==", Left: ColumnReferenceNode left, Right: ColumnReferenceNode right } &&
                ComparesByKey(left) && ComparesByKey(right))
            {
                yield return (left, right);
            }
        }
    }

    /// <summary>Whether the column compares its text as written or without case, which the index's keys allow for.</summary>
    private bool ComparesByKey(ColumnReferenceNode column) =>
        (ColumnCollation ?? _defaultColumnCollation)(column.ColumnName.Trim('`', '"', '[', ']')) is CollationType.Binary or CollationType.NoCase;

    private static bool IsQualifiedBy(ColumnReferenceNode column, HashSet<string> names) =>
        !string.IsNullOrWhiteSpace(column.TableAlias) && names.Contains(column.TableAlias.Trim('`', '"', '[', ']'));

    private static bool IsOuterColumn(ColumnReferenceNode column, InnerScope scope) =>
        string.IsNullOrWhiteSpace(column.TableAlias)
            ? column.ColumnName.Trim('`', '"', '[', ']') is var name && !scope.Columns.Contains(name) && !PseudoColumnNames.Contains(name)
            : !IsQualifiedBy(column, scope.Names);

    /// <summary>
    /// The right rows each left row is compared with in a join: those an equality of the ON condition allows, or every
    /// row when it has none that qualifies. The lookup is null for "every row" in both cases.
    /// </summary>
    private Func<Dictionary<string, object>, List<int>?> JoinCandidates(
        List<Dictionary<string, object>> left, List<Dictionary<string, object>> right, ExpressionNode? onCondition)
    {
        if (onCondition is not null && left.Count > 1 && right.Count >= MinimumIndexedJoinRows)
        {
            foreach (var (first, second) in ColumnEqualities(onCondition))
            {
                if ((JoinIndex(first, second, left, right) ?? JoinIndex(second, first, left, right)) is { } lookup)
                {
                    HashedJoins++;
                    return lookup;
                }
            }
        }

        return static _ => null;
    }

    private static IEnumerable<Dictionary<string, object>> RowsAt(List<Dictionary<string, object>> rows, List<int>? positions) =>
        positions is null ? rows : positions.Select(at => rows[at]);

    private Func<Dictionary<string, object>, List<int>?>? JoinIndex(
        ColumnReferenceNode leftColumn, ColumnReferenceNode rightColumn, List<Dictionary<string, object>> left, List<Dictionary<string, object>> right)
    {
        if (QualifiedKey(leftColumn) is not { } leftKey || QualifiedKey(rightColumn) is not { } rightKey ||
            !left[0].ContainsKey(leftKey) || left[0].ContainsKey(rightKey) ||
            !right.TrueForAll(row => row.ContainsKey(rightKey)) ||
            EqualityIndex.Build(right, row => row[rightKey]) is not { } index)
        {
            return null;
        }

        // A row that lacks the key, or has the right column's too, is compared with every right row.
        return row => row.TryGetValue(leftKey, out var value) && !row.ContainsKey(rightKey) ? index.Find(value) : null;
    }

    /// <summary>The key a join's rows carry a qualified column by; null when it is unqualified or is the enclosing row's.</summary>
    private string? QualifiedKey(ColumnReferenceNode column)
    {
        if (string.IsNullOrWhiteSpace(column.TableAlias))
        {
            return null;
        }

        var alias = column.TableAlias.Trim('`', '"', '[', ']');
        return _joinOuterRow is not null && _joinInnerNames?.Contains(alias) != true
            ? null
            : $"{alias}.{column.ColumnName.Trim('`', '"', '[', ']')}";
    }
}
