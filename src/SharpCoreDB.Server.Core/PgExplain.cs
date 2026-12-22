// <copyright file="PgExplain.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using System.Text;
using System.Text.Json;
using SharpCoreDB.Services;

/// <summary>
/// Answers <c>EXPLAIN</c> over the PostgreSQL wire protocol as PostgreSQL does: one <c>QUERY PLAN</c> column, a line of
/// text per plan node (<c>EXPLAIN SELECT …</c>) or one JSON document (<c>EXPLAIN (FORMAT JSON) SELECT …</c>, which
/// DB Deck, pgAdmin and DBeaver ask for to draw a plan). The plan is the engine's own (<see cref="QueryPlanExplainer"/>,
/// the one the gRPC Explain RPC returns), its operators named as PostgreSQL names them: a scan is a
/// <c>Seq Scan</c> with its relation, a filter is the <c>Filter</c> of the node below it.
/// <para>
/// The engine answered EXPLAIN in its own columns (version, format, plan), which the endpoint sent as DataRows the
/// client had not been told to expect: Npgsql dropped the connection ("unexpected backend message DataRow").
/// <c>ANALYZE</c>, which runs the statement, and the YAML and XML formats are refused (SQLSTATE 0A000).
/// </para>
/// </summary>
internal static class PgExplain
{
    /// <summary>The column EXPLAIN answers in.</summary>
    public const string Column = "QUERY PLAN";

    private const string FilterOperator = "Filter";

    /// <summary>Whether a statement is an EXPLAIN.</summary>
    public static bool IsExplain(string sql) => PgWireSql.Significant(sql) is { Count: > 0 } tokens && tokens[0].Is(sql, "EXPLAIN");

    /// <summary>
    /// Explains a statement: its plan's lines, or one JSON document.
    /// </summary>
    /// <param name="sql">The EXPLAIN statement.</param>
    /// <param name="validate">Runs the explained statement's EXPLAIN in the engine, which refuses a missing table or a statement it cannot explain.</param>
    /// <returns>The rows, each one value of <see cref="Column"/>.</returns>
    /// <exception cref="NotSupportedException">ANALYZE or a format other than TEXT and JSON was asked for.</exception>
    public static List<string> Explain(string sql, Action<string> validate)
    {
        var tokens = PgWireSql.Significant(sql);
        var start = PgWireSql.ExplainedStart(sql, tokens);
        var options = sql[(tokens[0].Start + tokens[0].Length)..start].Trim().Trim('(', ')');
        var words = options.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(static o => o.ToUpperInvariant()).ToList();
        var json = AsksForJson(words);
        var statement = PgWireSql.Rewrite(sql[start..].Trim().TrimEnd(';').Trim(), out _);
        validate(statement);
        var plan = QueryPlanExplainer.Explain(statement);
        return json ? [Json(plan.Root)] : Text(plan.Root);
    }

    /// <summary>Whether the options ask for JSON; ANALYZE and a format other than TEXT and JSON are refused.</summary>
    private static bool AsksForJson(List<string> words)
    {
        var json = false;
        var i = 0;
        while (i < words.Count)
        {
            var enabled = i + 1 >= words.Count || words[i + 1] is not ("FALSE" or "OFF" or "0");
            if (words[i] is "ANALYZE" or "ANALYSE" && enabled)
            {
                throw new NotSupportedException("EXPLAIN ANALYZE is not supported: it would run the statement");
            }

            if (words[i] == "FORMAT" && i + 1 < words.Count)
            {
                json = words[i + 1] switch
                {
                    "JSON" => true,
                    "TEXT" => false,
                    var other => throw new NotSupportedException($"EXPLAIN format {other} is not supported: use TEXT or JSON"),
                };
                i++;
            }

            i++;
        }

        return json;
    }

    /// <summary>
    /// The node PostgreSQL shows in place of <paramref name="node"/>, and the filter it carries: a filter is a
    /// condition of the node it filters, and a projection is the output list of the node below it, with no node of its own.
    /// </summary>
    private static (QueryPlanNode Node, string? Filter) Shown(QueryPlanNode node, string? filter)
    {
        while (node.Children.Count == 1 && node.Operator is FilterOperator or "Project")
        {
            if (node.Operator == FilterOperator)
            {
                filter = node.Detail;
            }

            node = node.Children[0];
        }

        return (node, filter);
    }

    /// <summary>The plan as PostgreSQL's JSON format writes it: an array holding one object with its root under <c>Plan</c>.</summary>
    private static string Json(QueryPlanNode root)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WritePropertyName("Plan");
            WriteJsonNode(writer, root, filter: null);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteJsonNode(Utf8JsonWriter writer, QueryPlanNode planNode, string? filter)
    {
        (var node, filter) = Shown(planNode, filter);
        writer.WriteStartObject();
        writer.WriteString("Node Type", NodeType(node));
        WriteOperatorFields(writer, node);
        if (filter is not null)
        {
            writer.WriteString("Filter", filter);
        }

        if (node.EstimatedRows is { } rows)
        {
            writer.WriteNumber("Plan Rows", rows);
        }

        if (node.EstimatedCost is { } cost)
        {
            writer.WriteNumber("Total Cost", cost);
        }

        if (node.Children.Count > 0)
        {
            writer.WritePropertyName("Plans");
            writer.WriteStartArray();
            foreach (var child in node.Children)
            {
                WriteJsonNode(writer, child, null);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteOperatorFields(Utf8JsonWriter writer, QueryPlanNode node)
    {
        switch (node.Operator)
        {
            case "Scan" when node.Target is not null:
                writer.WriteString("Relation Name", node.Target);
                writer.WriteString("Schema", "public");
                writer.WriteString("Alias", node.Target);
                break;
            case "Join":
                writer.WriteString("Join Type", "Inner");
                break;
            case "Aggregate":
                writer.WriteString("Strategy", node.Detail is null ? "Plain" : "Hashed");
                WriteKeys(writer, "Group Key", node.Detail);
                break;
            case "Sort":
                WriteKeys(writer, "Sort Key", node.Detail);
                break;
        }
    }

    private static void WriteKeys(Utf8JsonWriter writer, string name, string? detail)
    {
        if (detail is null)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (var key in detail.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            writer.WriteStringValue(key);
        }

        writer.WriteEndArray();
    }

    /// <summary>The plan as PostgreSQL's text format writes it: a line per node, each child under its parent after <c>-&gt;</c>.</summary>
    private static List<string> Text(QueryPlanNode root)
    {
        var lines = new List<string>();
        Write(root, depth: 0, inherited: null);
        return lines;

        void Write(QueryPlanNode planNode, int depth, string? inherited)
        {
            var (node, filter) = Shown(planNode, inherited);
            var indent = depth == 0 ? string.Empty : new string(' ', (depth * 6) - 6) + "  ->  ";
            var detailIndent = new string(' ', depth == 0 ? 2 : (depth * 6) + 2);
            lines.Add(indent + NodeType(node) + (node.Operator == "Scan" && node.Target is not null ? $" on {node.Target}" : string.Empty));
            if (KeyLine(node) is { } key)
            {
                lines.Add(detailIndent + key);
            }

            if (filter is not null)
            {
                lines.Add($"{detailIndent}Filter: {filter}");
            }

            foreach (var child in node.Children)
            {
                Write(child, depth + 1, null);
            }
        }
    }

    /// <summary>A sort's or an aggregate's keys as the text format shows them.</summary>
    private static string? KeyLine(QueryPlanNode node) => node.Detail is null
        ? null
        : node.Operator switch
        {
            "Sort" => $"Sort Key: {node.Detail}",
            "Aggregate" => $"Group Key: {node.Detail}",
            _ => null,
        };

    private static string NodeType(QueryPlanNode node) => node.Operator switch
    {
        "Scan" => node.Target is null ? "Result" : "Seq Scan",
        "Join" => "Nested Loop",
        "Project" => "Result",
        var other => other,
    };
}
