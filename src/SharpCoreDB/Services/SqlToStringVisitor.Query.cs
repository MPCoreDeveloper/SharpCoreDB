// <copyright file="SqlToStringVisitor.Query.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Collections.Generic;
using System.Linq;

/// <summary>
/// SQL to string visitor for debugging/logging - Query partial class.
/// Handles query-related visitors: SELECT, FROM, JOIN, WHERE, GROUP BY, ORDER BY, HAVING.
/// </summary>
public sealed partial class SqlToStringVisitor
{
    /// <inheritdoc/>
    protected override string VisitSelectCore(SelectNode node)
    {
        List<string> parts = ["SELECT"]; // ✅ C# 15: Collection expression

        if (node.IsDistinct)
            parts.Add("DISTINCT");

        var columns = node.Columns.Select(c => c.Accept(this));
        parts.Add(string.Join(", ", columns));

        if (node.From is not null) // ✅ C# 15: is not null pattern
        {
            parts.Add("FROM");
            parts.Add(node.From.Accept(this));
        }

        if (node.Where is not null) // ✅ C# 15: is not null pattern
            parts.Add(node.Where.Accept(this));

        if (node.GroupBy is not null) // ✅ C# 15: is not null pattern
            parts.Add(node.GroupBy.Accept(this));

        if (node.Having is not null) // ✅ C# 15: is not null pattern
            parts.Add(node.Having.Accept(this));

        if (node.OrderBy is not null) // ✅ C# 15: is not null pattern
            parts.Add(node.OrderBy.Accept(this));

        var limitClause = _dialect.FormatLimitClause(node.Limit, node.Offset);
        if (!string.IsNullOrEmpty(limitClause))
            parts.Add(limitClause);

        return string.Join(" ", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    /// <inheritdoc/>
    protected override string VisitColumnCore(ColumnNode node)
    {
        if (node.IsWildcard)
            return node.TableAlias is not null ? $"{node.TableAlias}.*" : "*"; // ✅ C# 15: is not null

        var col = node.TableAlias is not null // ✅ C# 15: is not null pattern
            ? $"{_dialect.QuoteIdentifier(node.TableAlias)}.{_dialect.QuoteIdentifier(node.Name)}"
            : node.IsDoubleQuoted ? QuoteDoubleQuotedName(node.Name) : _dialect.QuoteIdentifier(node.Name);

        if (!string.IsNullOrEmpty(node.AggregateFunction))
            col = $"{node.AggregateFunction}({col})";

        if (!string.IsNullOrEmpty(node.Alias))
            col += $" AS {_dialect.QuoteIdentifier(node.Alias)}";

        return col;
    }

    /// <inheritdoc/>
    protected override string VisitFromCore(FromNode node)
    {
        string from;
        if (node.WithSubquery is not null)
        {
            from = $"({RenderWith(node.WithSubquery)})";
        }
        else if (node.CompoundSubquery is not null)
        {
            from = $"({node.CompoundSubquery.Accept(this)})";
        }
        else if (node.Subquery is not null)
        {
            from = $"({node.Subquery.Accept(this)})";
        }
        else
        {
            from = _dialect.QuoteIdentifier(node.TableName);
        }

        if (!string.IsNullOrEmpty(node.Alias))
            from += $" AS {_dialect.QuoteIdentifier(node.Alias)}";

        var joins = node.Joins.Select(j => j.Accept(this));
        return string.Join(" ", [from, .. joins]); // ✅ C# 15: Collection expression + spread operator
    }

    /// <summary>Renders a WITH clause read as a derived table: <c>WITH [RECURSIVE] name [(cols)] AS (query), … outer</c>.</summary>
    /// <param name="with">The clause.</param>
    /// <returns>The clause as SQL.</returns>
    private string RenderWith(WithNode with)
    {
        var ctes = with.CommonTableExpressions.Select(cte =>
        {
            var columns = cte.ColumnNames.Count > 0
                ? $"{_dialect.QuoteIdentifier(cte.Name)}({string.Join(", ", cte.ColumnNames.Select(_dialect.QuoteIdentifier))})"
                : _dialect.QuoteIdentifier(cte.Name);
            return $"{columns} AS ({cte.Query.Accept(this)})";
        });

        return $"WITH {(with.IsRecursive ? "RECURSIVE " : string.Empty)}{string.Join(", ", ctes)} {with.OuterQuery.Accept(this)}";
    }

    /// <inheritdoc/>
    protected override string VisitJoinCore(JoinNode node)
    {
        var joinType = node.IsNatural
            ? node.Type switch
            {
                JoinNode.JoinType.Left => "NATURAL LEFT OUTER JOIN",
                JoinNode.JoinType.Right => "NATURAL RIGHT OUTER JOIN",
                JoinNode.JoinType.Full => "NATURAL FULL OUTER JOIN",
                JoinNode.JoinType.Cross => "NATURAL CROSS JOIN",
                _ => "NATURAL JOIN"
            }
            : node.Type switch // ✅ C# 15: Switch expression
            {
                JoinNode.JoinType.Inner => "INNER JOIN",
                JoinNode.JoinType.Left => "LEFT OUTER JOIN",
                JoinNode.JoinType.Right => "RIGHT OUTER JOIN",
                JoinNode.JoinType.Full => "FULL OUTER JOIN",
                JoinNode.JoinType.Cross => "CROSS JOIN",
                _ => "JOIN"
            };

        var parts = new[] { joinType, node.Table.Accept(this) };

        if (node.UsingColumns.Count > 0)
            parts = [.. parts, $"USING ({string.Join(", ", node.UsingColumns.Select(_dialect.QuoteIdentifier))})"];
        else if (node.OnCondition is not null) // ✅ C# 15: is not null pattern
            parts = [.. parts, $"ON {node.OnCondition.Accept(this)}"]; // ✅ C# 15: Collection expression + spread

        return string.Join(" ", parts);
    }

    /// <inheritdoc/>
    protected override string VisitWhereCore(WhereNode node) =>
        $"WHERE {node.Condition.Accept(this)}";

    /// <inheritdoc/>
    protected override string VisitBinaryExpressionCore(BinaryExpressionNode node)
    {
        if (node.Operator.Equals("NOT", StringComparison.OrdinalIgnoreCase))
        {
            var operand = (node.Left ?? node.Right)?.Accept(this) ?? "NULL";
            return $"(NOT {operand})";
        }

        var left = node.Left?.Accept(this) ?? "NULL"; // ✅ C# 15: Null-coalescing
        var right = node.Right?.Accept(this) ?? "NULL";
        return $"({left} {node.Operator} {right})";
    }

    /// <inheritdoc/>
    protected override string VisitLiteralCore(LiteralNode node) =>
        node.Value switch // ✅ C# 15: Switch expression with pattern matching
        {
            null => "NULL",
            string s => $"'{s.Replace("'", "''")}'",
            bool b => b ? "1" : "0",
            _ => node.Value.ToString() ?? "NULL"
        };

    /// <inheritdoc/>
    protected override string VisitColumnReferenceCore(ColumnReferenceNode node) =>
        node.TableAlias is not null // ✅ C# 15: is not null pattern
            ? $"{_dialect.QuoteIdentifier(node.TableAlias)}.{_dialect.QuoteIdentifier(node.ColumnName)}"
            : node.IsDoubleQuoted ? QuoteDoubleQuotedName(node.ColumnName) : _dialect.QuoteIdentifier(node.ColumnName);

    /// <summary>
    /// Renders an unqualified double-quoted name with double quotes rather than the dialect's identifier quotes: SQLite's
    /// rule that a double-quoted name which is not a column is a string literal depends on the double-quote spelling.
    /// </summary>
    private static string QuoteDoubleQuotedName(string name) =>
        $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <inheritdoc/>
    protected override string VisitParameterCore(ParameterNode node) =>
        "@" + node.ParameterName; // Simple parameter formatting for debugging / logging

    /// <inheritdoc/>
    protected override string VisitInExpressionCore(InExpressionNode node)
    {
        var expr = node.Expression?.Accept(this) ?? "NULL";
        var op = node.IsNot ? "NOT IN" : "IN";

        if (node.Subquery is not null) // ✅ C# 15: is not null pattern
            return $"{expr} {op} ({node.Subquery.Accept(this)})";

        var values = node.Values.Select(v => v.Accept(this));
        return $"{expr} {op} ({string.Join(", ", values)})";
    }

    /// <inheritdoc/>
    protected override string VisitOrderByCore(OrderByNode node)
    {
        var items = node.Items.Select(i =>
        {
            var col = i.Expression ?? i.Column.Accept(this);
            return i.IsAscending ? col : $"{col} DESC";
        });
        return $"ORDER BY {string.Join(", ", items)}";
    }

    /// <inheritdoc/>
    protected override string VisitGroupByCore(GroupByNode node)
    {
        var columns = node.Columns.Select(c => c.Accept(this));
        return $"GROUP BY {string.Join(", ", columns)}";
    }

    /// <inheritdoc/>
    protected override string VisitHavingCore(HavingNode node) =>
        $"HAVING {node.Condition.Accept(this)}";

    /// <inheritdoc/>
    protected override string VisitFunctionCallCore(FunctionCallNode node)
    {
        var funcName = _dialect.TranslateFunction(node.FunctionName);
        var distinct = node.IsDistinct ? "DISTINCT " : "";
        var args = node.Arguments.Select(a => a.Accept(this));
        return $"{funcName}({distinct}{string.Join(", ", args)})";
    }

    /// <inheritdoc/>
    protected override string VisitGraphTraverseCore(GraphTraverseNode node)
    {
        var startNode = node.StartNode?.Accept(this) ?? "?";
        var maxDepth = node.MaxDepth?.Accept(this) ?? "?";
        var strategy = node.Strategy == "DFS" ? ", 'DFS'" : "";
        return $"GRAPH_TRAVERSE({node.TableName}, {startNode}, '{node.RelationshipColumn}', {maxDepth}{strategy})";
    }

    /// <inheritdoc/>
    protected override string VisitSetOperationCore(SetOperationNode node)
    {
        var left = node.Left.Accept(this);
        var right = node.Right.Accept(this);

        static string Keyword(SetOperationType operation) => operation switch
        {
            SetOperationType.Union => "UNION",
            SetOperationType.UnionAll => "UNION ALL",
            SetOperationType.Intersect => "INTERSECT",
            SetOperationType.IntersectAll => "INTERSECT ALL",
            SetOperationType.Except => "EXCEPT",
            SetOperationType.ExceptAll => "EXCEPT ALL",
            _ => "UNION",
        };

        var result = $"{left} {Keyword(node.Operation)} {right}";
        foreach (var (operation, arm) in node.FollowingArms)
        {
            result += $" {Keyword(operation)} {arm.Accept(this)}";
        }

        if (node.OrderBy?.Items.Count > 0)
        {
            result += " " + node.OrderBy.Accept(this);
        }

        if (node.Limit is not null)
        {
            result += $" LIMIT {node.Limit}";
            if (node.Offset is not null)
                result += $" OFFSET {node.Offset}";
        }

        return result;
    }
}
