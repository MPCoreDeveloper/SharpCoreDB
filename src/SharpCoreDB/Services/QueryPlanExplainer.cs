// <copyright file="QueryPlanExplainer.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>One operator in the versioned query-plan contract (issue #569).</summary>
/// <param name="Operator">The operator name: <c>Project</c>, <c>Limit</c>, <c>Sort</c>, <c>Aggregate</c>, <c>Filter</c>, <c>Join</c> or <c>Scan</c>.</param>
/// <param name="Target">The object the operator reads (a table name for <c>Scan</c>), when there is one.</param>
/// <param name="Detail">A short, single-line description (bounded), when there is one.</param>
/// <param name="EstimatedRows">Estimated rows, when statistics are available; <c>null</c> in v1 (no statistics yet).</param>
/// <param name="ActualRows">Actual rows from a measured run; <c>null</c> when the plan was not executed.</param>
/// <param name="EstimatedCost">Estimated cost; <c>null</c> in v1.</param>
/// <param name="Children">Child operators, in execution order.</param>
public sealed record QueryPlanNode(
    string Operator,
    string? Target,
    string? Detail,
    long? EstimatedRows,
    long? ActualRows,
    double? EstimatedCost,
    IReadOnlyList<QueryPlanNode> Children);

/// <summary>
/// The versioned, JSON-serializable query plan (issue #569): the operator tree for a SELECT, identical over the embedded
/// engine and the gRPC server. The shape is additive — <see cref="Version"/> is bumped only when a field is removed or
/// its meaning changes; new fields may be added within a version.
/// </summary>
/// <param name="Version">The contract version; <see cref="QueryPlanExplainer.CurrentVersion"/>.</param>
/// <param name="Statement">The explained statement, trimmed of a trailing semicolon.</param>
/// <param name="Root">The root operator.</param>
public sealed record QueryPlan(
    int Version,
    string Statement,
    QueryPlanNode Root)
{
    /// <summary>Serializes the plan with the stable contract shape (property order = declaration order).</summary>
    /// <returns>The JSON text.</returns>
    /// <remarks>
    /// Through the source-generated metadata (<see cref="AotJsonSerializer"/>) rather than
    /// <c>JsonSerializer.Serialize(object)</c>: the reflection overload is <c>[RequiresUnreferencedCode]</c> and
    /// <c>[RequiresDynamicCode]</c>, so it raised IL2026/IL3050 for every native-AOT consumer of the plan — the very
    /// deployment shape this contract exists for (embedded engine and gRPC server producing identical JSON).
    /// </remarks>
    public string ToJson() => AotJsonSerializer.Serialize(this);
}

/// <summary>
/// Builds the versioned query plan for a SELECT (issue #569). It is deliberately a <b>logical</b> plan derived from the
/// statement text alone — no table, no statistics — so the embedded engine and the gRPC server produce byte-identical
/// JSON for the same SQL. Estimated/actual rows and cost are <c>null</c> in v1; wiring real statistics is additive and
/// does not change the shape.
/// </summary>
public static class QueryPlanExplainer
{
    /// <summary>The current contract version.</summary>
    public const int CurrentVersion = 1;

    private const int DetailLength = 120;

    private static readonly Regex TableReference = new(
        @"\b(?:FROM|JOIN)\s+(?<name>[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex AggregateCall = new(
        @"\b(?:COUNT|SUM|AVG|MIN|MAX|STDDEV|VARIANCE|TOTAL|GROUP_CONCAT)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex LimitValue = new(
        @"\bLIMIT\s+(?<n>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Builds the plan for <paramref name="sql"/>.</summary>
    /// <param name="sql">A SELECT statement (leading <c>EXPLAIN</c> already stripped).</param>
    /// <returns>The versioned plan.</returns>
    /// <exception cref="InvalidOperationException">The statement is not a SELECT.</exception>
    public static QueryPlan Explain(string sql)
    {
        var statement = (sql ?? string.Empty).Trim().TrimEnd(';').Trim();
        if (!statement.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("EXPLAIN only supports SELECT queries");
        }

        var selectClause = SelectClause(statement);
        var aggregate = AggregateCall.IsMatch(selectClause) || HasKeyword(statement, "GROUP BY");

        var tableNames = new List<string>();
        foreach (Match match in TableReference.Matches(statement))
        {
            var name = match.Groups["name"].Value.Trim('"', '[', ']', '`');
            if (name.Length > 0 && !tableNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                tableNames.Add(name);
            }
        }

        QueryPlanNode node = tableNames.Count switch
        {
            0 => new QueryPlanNode("Scan", null, null, null, null, null, []),
            1 => new QueryPlanNode("Scan", tableNames[0], null, null, null, null, []),
            _ => new QueryPlanNode(
                "Join",
                null,
                $"{tableNames.Count} tables",
                null,
                null,
                null,
                [.. tableNames.ConvertAll(name => new QueryPlanNode("Scan", name, null, null, null, null, []))]),
        };

        if (HasKeyword(statement, "WHERE"))
        {
            node = new QueryPlanNode("Filter", null, DetailAfter(statement, "WHERE"), null, null, null, [node]);
        }

        if (aggregate)
        {
            node = new QueryPlanNode(
                "Aggregate",
                null,
                HasKeyword(statement, "GROUP BY") ? DetailAfter(statement, "GROUP BY") : null,
                null,
                null,
                null,
                [node]);
        }

        if (HasKeyword(statement, "ORDER BY"))
        {
            node = new QueryPlanNode("Sort", null, DetailAfter(statement, "ORDER BY"), null, null, null, [node]);
        }

        var limit = LimitValue.Match(statement);
        if (limit.Success)
        {
            node = new QueryPlanNode("Limit", null, limit.Groups["n"].Value, null, null, null, [node]);
        }

        node = new QueryPlanNode("Project", null, Truncate(selectClause), null, null, null, [node]);
        return new QueryPlan(CurrentVersion, statement, node);
    }

    private static string SelectClause(string statement)
    {
        var fromIndex = IndexOfKeyword(statement, " FROM ");
        return (fromIndex < 0 ? statement["SELECT".Length..] : statement["SELECT".Length..fromIndex]).Trim();
    }

    private static bool HasKeyword(string statement, string keyword) => IndexOfKeyword(statement, $" {keyword} ") >= 0;

    private static int IndexOfKeyword(string statement, string keyword) =>
        statement.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);

    private static string? DetailAfter(string statement, string keyword)
    {
        var index = IndexOfKeyword(statement, $" {keyword} ");
        if (index < 0)
        {
            return null;
        }

        var start = index + keyword.Length + 2;
        if (start >= statement.Length)
        {
            return null;
        }

        var rest = statement[start..];
        foreach (var boundary in ClauseBoundaries)
        {
            var cut = rest.IndexOf(boundary, StringComparison.OrdinalIgnoreCase);
            if (cut > 0)
            {
                rest = rest[..cut];
            }
        }

        return Truncate(rest);
    }

    private static readonly string[] ClauseBoundaries = [" ORDER BY ", " GROUP BY ", " LIMIT ", " WHERE "];

    private static string Truncate(string text)
    {
        var single = text.Trim().ReplaceLineEndings(" ");
        return single.Length <= DetailLength ? single : single[..DetailLength] + "…";
    }
}