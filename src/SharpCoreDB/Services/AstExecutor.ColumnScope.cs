// <copyright file="AstExecutor.ColumnScope.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Linq;

/// <summary>
/// AstExecutor partial: SQLite's "no such column" on the AST path (joins, CTEs, subqueries, derived tables). A name
/// that no source of the statement has was read as NULL: <c>… JOIN u ON t.a = u.xs</c> joined nothing and
/// <c>WHERE NOT EXISTS (SELECT 1 FROM t WHERE xs = 1)</c> kept every row. A statement is checked once, before its
/// first row is read, against the columns of its FROM sources and of the enclosing statements, as SQLite checks it
/// when it prepares the statement.
/// </summary>
internal sealed partial class AstExecutor
{
    /// <summary>The statements already checked; a correlated subquery runs once per outer row.</summary>
    private readonly HashSet<SelectNode> _columnCheckedSelects = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// One FROM source: the name it is qualified by and its columns, or <see langword="null"/> columns when this
    /// check cannot know them (a derived table, a view, a table-valued function), so any name may be its.
    /// </summary>
    private sealed record ScopeSource(string Name, string? Alias, IReadOnlyList<string>? Columns)
    {
        public bool Has(string column) =>
            Columns is null ||
            Columns.Any(name => name.Equals(column, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("." + column, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Raises "no such column" for the first name in <paramref name="select"/>, or in a subquery of it, that none of
    /// its sources (nor an enclosing statement's) has. Runs once per statement.
    /// </summary>
    internal void ThrowIfUnknownColumn(SelectNode select)
    {
        if (_columnCheckedSelects.Contains(select))
        {
            return;
        }

        CheckSelect(select, []);
    }

    private void CheckSelect(SelectNode select, List<List<ScopeSource>> enclosing)
    {
        if (!_columnCheckedSelects.Add(select))
        {
            return;
        }

        var sources = new List<ScopeSource>();
        if (select.From is { } from)
        {
            AddSource(from, sources);
            foreach (var join in AllJoins(from))
            {
                AddSource(join.Table, sources);
            }
        }

        List<List<ScopeSource>> scopes = [sources, .. enclosing];
        var selectAliases = SelectAliases(select);

        // The select list cannot read its own aliases; WHERE, GROUP BY, HAVING and ORDER BY can, as in SQLite.
        foreach (var item in select.Columns)
        {
            CheckItem(item, scopes);
        }

        CheckJoinConditions(select.From, scopes);
        CheckSelectClauses(select, scopes, selectAliases);
    }

    private static HashSet<string> SelectAliases(SelectNode select)
    {
        var selectAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in select.Columns.Where(static item => !string.IsNullOrEmpty(item.Alias)))
        {
            selectAliases.Add(item.Alias!);
        }

        return selectAliases;
    }

    private void CheckJoinConditions(FromNode? from, List<List<ScopeSource>> scopes)
    {
        if (from is null)
        {
            return;
        }

        foreach (var join in AllJoins(from))
        {
            Check(join.OnCondition, scopes, selectAliases: null);
        }
    }

    private void CheckSelectClauses(SelectNode select, List<List<ScopeSource>> scopes, HashSet<string> selectAliases)
    {
        Check(select.Where?.Condition, scopes, selectAliases);
        if (select.GroupBy is { } groupBy)
        {
            for (int i = 0; i < groupBy.Columns.Count; i++)
            {
                var expression = i < groupBy.Expressions.Count ? groupBy.Expressions[i] : null;
                Check(expression ?? groupBy.Columns[i], scopes, selectAliases);
            }
        }

        Check(select.Having?.Condition, scopes, selectAliases);
        if (select.OrderBy is not { } orderBy)
        {
            return;
        }

        foreach (var item in orderBy.Items.Where(static item => item.OrdinalPosition is null))
        {
            Check(item.Node ?? item.Column, scopes, selectAliases);
        }
    }

    /// <summary>Every join of <paramref name="from"/>, including those the parser nests in a joined table's own node.</summary>
    private static IEnumerable<JoinNode> AllJoins(FromNode from)
    {
        foreach (var join in from.Joins)
        {
            yield return join;
            foreach (var nested in AllJoins(join.Table))
            {
                yield return nested;
            }
        }
    }

    private void AddSource(FromNode from, List<ScopeSource> sources)
    {
        if (from.JsonTableFunction is not null)
        {
            // Issue #956: json_each and json_tree declare the same eight columns whatever the document is; SQL Server's
            // OPENJSON declares key/value/type or the columns of its WITH clause (issue #1029).
            sources.Add(new ScopeSource(from.TableName, from.Alias, from.JsonTableColumnNames));
            return;
        }

        if (from.Subquery is { } derived)
        {
            IReadOnlyList<string>? derivedColumns = from.ColumnAliases.Count > 0
                ? from.ColumnAliases
                : DerivedColumns(derived);
            sources.Add(new ScopeSource(from.Alias ?? from.TableName, from.Alias, derivedColumns));
            return;
        }

        if (from.ValuesSubquery is { } values)
        {
            sources.Add(new ScopeSource(
                from.Alias ?? from.TableName,
                from.Alias,
                ValuesColumnNames(values, from.ColumnAliases)));
            return;
        }

        if (from.CompoundSubquery is not null || from.WithSubquery is not null || string.IsNullOrEmpty(from.TableName))
        {
            sources.Add(new ScopeSource(from.Alias ?? from.TableName, from.Alias, Columns: null));
            return;
        }

        IReadOnlyList<string>? columns = null;
        if (_commonTables.TryGetValue(from.TableName, out var cte))
        {
            columns = cte.Columns.Count > 0 ? cte.Columns : null;
        }
        else if (FindTable(from.TableName) is { } table and (DataStructures.Table or SingleFileTable))
        {
            // The engine's own tables; another ITable (a virtual table, a test double) is left open.
            columns = table.Columns;
        }

        sources.Add(new ScopeSource(from.TableName, from.Alias, columns));
    }

    /// <summary>
    /// The column names a derived table answers when its select list names each one (<c>a</c>, <c>x.a</c>,
    /// <c>expr AS k</c>); <see langword="null"/> when an item is <c>*</c> or an expression without an alias, whose
    /// name this check does not work out.
    /// </summary>
    private static List<string>? DerivedColumns(SelectNode derived)
    {
        var names = new List<string>(derived.Columns.Count);
        foreach (var item in derived.Columns)
        {
            if (item.IsWildcard)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(item.Alias))
            {
                names.Add(item.Alias);
            }
            else if (item.Expression is null or ColumnReferenceNode && item.AggregateFunction is null &&
                     !string.IsNullOrEmpty(item.Name))
            {
                names.Add(item.Expression is ColumnReferenceNode reference ? reference.ColumnName : item.Name);
            }
            else
            {
                return null;
            }
        }

        return names;
    }

    private ITable? FindTable(string name)
    {
        if (_tables.TryGetValue(name, out var table))
        {
            return table;
        }

        foreach (var (key, value) in _tables)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private void CheckItem(ColumnNode item, List<List<ScopeSource>> scopes)
    {
        if (item.IsWildcard)
        {
            return;
        }

        if (item.Expression is not null)
        {
            Check(item.Expression, scopes, selectAliases: null);
        }
        else if (!string.IsNullOrEmpty(item.Name))
        {
            ThrowIfUnknown(item.TableAlias, item.Name, item.IsDoubleQuoted, scopes, selectAliases: null);
        }

        Check(item.WindowFilter, scopes, selectAliases: null);
    }

    private void Check(ExpressionNode? node, List<List<ScopeSource>> scopes, HashSet<string>? selectAliases)
    {
        switch (node)
        {
            case null:
                return;
            case ColumnReferenceNode column:
                ThrowIfUnknown(column.TableAlias, column.ColumnName, column.IsDoubleQuoted, scopes, selectAliases);
                return;
            case BinaryExpressionNode binary:
                Check(binary.Left, scopes, selectAliases);
                Check(binary.Right, scopes, selectAliases);
                return;
            case InExpressionNode inExpression:
                Check(inExpression.Expression, scopes, selectAliases);
                foreach (var value in inExpression.Values)
                {
                    Check(value, scopes, selectAliases);
                }

                if (inExpression.Subquery is not null)
                {
                    CheckSelect(inExpression.Subquery, scopes);
                }

                return;
            case CaseExpressionNode caseExpression:
                Check(caseExpression.Operand, scopes, selectAliases);
                foreach (var when in caseExpression.Whens)
                {
                    Check(when.Condition, scopes, selectAliases);
                    Check(when.Result, scopes, selectAliases);
                }

                Check(caseExpression.Else, scopes, selectAliases);
                return;
            case FunctionCallNode call:
                foreach (var argument in call.Arguments)
                {
                    Check(argument, scopes, selectAliases);
                }

                return;
            case WindowFunctionNode window:
                Check(window.Call, scopes, selectAliases);
                Check(window.Filter, scopes, selectAliases);
                foreach (var partition in window.Window.PartitionBy)
                {
                    Check(partition, scopes, selectAliases);
                }

                return;
            case SubqueryExpressionNode subquery:
                CheckSelect(subquery.Query, scopes);
                return;
            default:
                return;
        }
    }

    private static void ThrowIfUnknown(
        string? qualifier, string name, bool doubleQuoted, List<List<ScopeSource>> scopes, HashSet<string>? selectAliases)
    {
        if (IsKnown(qualifier, name, doubleQuoted, scopes, selectAliases))
        {
            return;
        }

        throw new InvalidOperationException(
            $"no such column: {(string.IsNullOrEmpty(qualifier) ? name : $"{qualifier}.{name}")}");
    }

    /// <summary>Whether <paramref name="name"/> is a bare identifier: a letter or underscore, then letters, digits, underscores.</summary>
    internal static bool IsPlainName(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKnown(
        string? qualifier, string name, bool doubleQuoted, List<List<ScopeSource>> scopes, HashSet<string>? selectAliases)
    {
        // Not a name: `*` (COUNT(*)), a number, a literal or an expression the parser kept as text (ORDER BY
        // LENGTH(name)). SQLite reads a double-quoted name that no source has as a string, and the CURRENT_* keywords
        // reach here as names.
        if (!IsPlainName(name) || (doubleQuoted && string.IsNullOrEmpty(qualifier)) || IsAlwaysKnown(name))
        {
            return true;
        }

        foreach (var source in scopes.SelectMany(static scope => scope))
        {
            if (string.IsNullOrEmpty(qualifier))
            {
                if (source.Has(name))
                {
                    return true;
                }
            }
            else if (qualifier.Equals(source.Alias ?? source.Name, StringComparison.OrdinalIgnoreCase) ||
                     qualifier.Equals(source.Name, StringComparison.OrdinalIgnoreCase))
            {
                return source.Has(name);
            }
        }

        return string.IsNullOrEmpty(qualifier) && selectAliases is not null && selectAliases.Contains(name);
    }

    private static bool IsAlwaysKnown(string name) =>
        SqlParser.IsCurrentTimeKeyword(name) ||
        name.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("FALSE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);
}
