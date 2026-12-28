// <copyright file="JsonPathPredicate.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// The predicate shape a JSON path index can answer (issue #957, SQL/JSON tier 4): an equality between a JSON path of
/// one column and a constant.
/// <para>
/// The shapes are the ones the SQL/JSON epic established — <c>json_extract(doc, '$.p')</c>,
/// <c>JSON_VALUE(doc, '$.p')</c>, <c>doc -&gt; '$.p'</c> and <c>doc -&gt;&gt; '$.p'</c> — against a literal or a bound
/// parameter, in either operand order and as any conjunct of an AND. One reader serves both the AST executor and the
/// legacy single-table path, so the two routes agree on which predicate the index may answer.
/// </para>
/// </summary>
internal static class JsonPathPredicate
{
    /// <summary>
    /// A cheap gate before the statement is parsed: does the WHERE text mention one of the JSON path spellings at all?
    /// A table with a JSON path index pays one substring test per SELECT that names none of them.
    /// </summary>
    /// <param name="where">The WHERE clause text.</param>
    /// <returns><see langword="true"/> when the text may hold a JSON path expression.</returns>
    internal static bool MentionsJsonPath(string? where) =>
        where is not null &&
        (where.Contains("->", StringComparison.Ordinal) ||
            where.Contains("json_extract", StringComparison.OrdinalIgnoreCase) ||
            where.Contains("json_value", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Finds a JSON path equality in a WHERE condition — the predicate itself, or one conjunct of an AND.
    /// </summary>
    /// <param name="condition">The WHERE condition.</param>
    /// <param name="parameters">The bound parameters, by name without its marker.</param>
    /// <param name="column">The column the predicate reads its JSON document from.</param>
    /// <param name="path">The JSON path.</param>
    /// <param name="constant">The constant the extracted value is compared against.</param>
    /// <returns><see langword="true"/> when such a predicate was found.</returns>
    internal static bool TryFind(
        ExpressionNode? condition,
        IReadOnlyDictionary<string, object?>? parameters,
        out string column,
        out string path,
        out object constant)
    {
        column = string.Empty;
        path = string.Empty;
        constant = string.Empty;
        if (condition is not BinaryExpressionNode binary)
        {
            return false;
        }

        if (binary.Operator.Equals("AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryFind(binary.Left, parameters, out column, out path, out constant) ||
                TryFind(binary.Right, parameters, out column, out path, out constant);
        }

        if (binary.Operator != "=")
        {
            return false;
        }

        return (TryReadJsonPathExpression(binary.Left, parameters, out column, out path) &&
                TryReadConstant(binary.Right, parameters, out constant)) ||
            (TryReadJsonPathExpression(binary.Right, parameters, out column, out path) &&
                TryReadConstant(binary.Left, parameters, out constant));
    }

    /// <summary>
    /// Finds the JSON path equality of a SELECT statement by parsing it: the entry point of the legacy single-table
    /// path, which holds the statement's text but not its tree.
    /// </summary>
    /// <param name="sql">The SELECT statement.</param>
    /// <param name="parameters">The bound parameters, by name without its marker.</param>
    /// <param name="column">The column the predicate reads its JSON document from.</param>
    /// <param name="path">The JSON path.</param>
    /// <param name="constant">The constant the extracted value is compared against.</param>
    /// <returns><see langword="true"/> when the statement's WHERE holds such a predicate.</returns>
    internal static bool TryFindInStatement(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters,
        out string column,
        out string path,
        out object constant)
    {
        column = string.Empty;
        path = string.Empty;
        constant = string.Empty;

        SelectNode? select;
        try
        {
            select = new EnhancedSqlParser().Parse(sql) as SelectNode;
        }
        catch (Exception exception) when (exception is SqlSyntaxException or InvalidOperationException)
        {
            return false;
        }

        return TryFind(select?.Where?.Condition, parameters, out column, out path, out constant);
    }

    /// <summary>
    /// Reads a JSON path expression of one column: <c>json_extract(col, '$.p')</c>, <c>JSON_VALUE(col, '$.p')</c>,
    /// <c>col -&gt; '$.p'</c> or <c>col -&gt;&gt; '$.p'</c>, with the path written as a constant.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="parameters">The bound parameters.</param>
    /// <param name="column">The column, when the shape matched.</param>
    /// <param name="path">The JSON path, when the shape matched.</param>
    /// <returns><see langword="true"/> when the expression is that shape.</returns>
    private static bool TryReadJsonPathExpression(
        ExpressionNode? expression,
        IReadOnlyDictionary<string, object?>? parameters,
        out string column,
        out string path)
    {
        column = string.Empty;
        path = string.Empty;

        switch (expression)
        {
            case FunctionCallNode { Arguments.Count: 2 } call
                when call.FunctionName.Equals("json_extract", StringComparison.OrdinalIgnoreCase) ||
                    call.FunctionName.Equals("JSON_VALUE", StringComparison.OrdinalIgnoreCase):
                return TryReadColumn(call.Arguments[0], out column) &&
                    TryReadConstant(call.Arguments[1], parameters, out object? pathValue) &&
                    TryReadPathText(pathValue, out path);

            case BinaryExpressionNode { Operator: "->" or "->>" } arrow:
                return TryReadColumn(arrow.Left, out column) &&
                    TryReadConstant(arrow.Right, parameters, out object? rightValue) &&
                    TryReadPathText(rightValue, out path);

            default:
                return false;
        }
    }

    /// <summary>Whether a node is a column the WHERE resolves against the row's column names.</summary>
    /// <param name="expression">The node.</param>
    /// <param name="column">The column name.</param>
    /// <returns><see langword="true"/> for a column reference.</returns>
    private static bool TryReadColumn(ExpressionNode expression, out string column)
    {
        column = expression is ColumnReferenceNode reference && !string.IsNullOrWhiteSpace(reference.ColumnName)
            ? reference.ColumnName
            : string.Empty;

        return column.Length > 0;
    }

    /// <summary>Reads a constant: a literal or a bound parameter.</summary>
    /// <param name="expression">The node.</param>
    /// <param name="parameters">The bound parameters.</param>
    /// <param name="value">The constant's value.</param>
    /// <returns><see langword="true"/> when the node is a constant.</returns>
    private static bool TryReadConstant(
        ExpressionNode? expression, IReadOnlyDictionary<string, object?>? parameters, out object value)
    {
        switch (expression)
        {
            case LiteralNode literal when literal.Value is not null:
                value = literal.Value;
                return true;

            case ParameterNode parameter when parameters is not null && parameters.TryGetValue(
                parameter.ParameterName.TrimStart('@', ':'), out object? bound) && bound is not null:
                value = bound;
                return true;

            default:
                value = string.Empty;
                return false;
        }
    }

    /// <summary>Reads a path operand: the text of a JSON path literal.</summary>
    /// <param name="value">The constant's value.</param>
    /// <param name="path">The path text.</param>
    /// <returns><see langword="true"/> when the constant names a path.</returns>
    private static bool TryReadPathText(object value, out string path)
    {
        path = value as string ?? string.Empty;
        return path.Length > 0;
    }
}
