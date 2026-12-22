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
        var json = false;
        var start = PgWireSql.ExplainedStart(sql, tokens);
        var options = sql[(tokens[0].Start + tokens[0].Length)..start].Trim().Trim('(', ')');
        var words = options.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(static o => o.ToUpperInvariant()).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var enabled = i + 1 >= words.Count || words[i + 1] is not ("FALSE" or "OFF" or "0");
            switch (word)
            {
                case "ANALYZE" or "ANALYSE" when enabled:
                    throw new NotSupportedException("EXPLAIN ANALYZE is not supported: it would run the statement");
                case "FORMAT" when i + 1 < words.Count:
                    json = words[++i] switch
                    {
                        "JSON" => true,
                        "TEXT" => false,
                        var other => throw new NotSupportedException($"EXPLAIN format {other} is not supported: use TEXT or JSON"),
                    };
                    break;
            }
        }

        var statement = PgWireSql.Rewrite(sql[start..].Trim().TrimEnd(';').Trim(), out _);
        validate(statement);
        var plan = QueryPlanExplainer.Explain(statement);
        return json ? [Json(plan.Root)] : Text(plan.Root);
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
            Write(writer, root, filter: null);
            writer.WriteEndObject();
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());

        static void Write(Utf8JsonWriter writer, QueryPlanNode node, string? filter)
        {
            // A filter is a condition of the node it filters, as PostgreSQL shows it.
            if (node.Operator == "Filter" && node.Children.Count == 1)
            {
                Write(writer, node.Children[0], node.Detail);
                return;
            }

            // The projection is the output list of the node below it; PostgreSQL shows no node for it.
            if (node.Operator == "Project" && node.Children.Count == 1)
            {
                Write(writer, node.Children[0], filter);
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("Node Type", NodeType(node));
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
                    Write(writer, child, null);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        static void WriteKeys(Utf8JsonWriter writer, string name, string? detail)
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
    }

    /// <summary>The plan as PostgreSQL's text format writes it: a line per node, each child under its parent after <c>-&gt;</c>.</summary>
    private static List<string> Text(QueryPlanNode root)
    {
        var lines = new List<string>();
        Write(root, depth: 0, filter: null);
        return lines;

        void Write(QueryPlanNode node, int depth, string? filter)
        {
            if (node.Operator == "Filter" && node.Children.Count == 1)
            {
                Write(node.Children[0], depth, node.Detail);
                return;
            }

            if (node.Operator == "Project" && node.Children.Count == 1)
            {
                Write(node.Children[0], depth, filter);
                return;
            }

            var indent = depth == 0 ? string.Empty : new string(' ', (depth * 6) - 6) + "  ->  ";
            var detailIndent = new string(' ', depth == 0 ? 2 : (depth * 6) + 2);
            var head = NodeType(node) + (node.Operator == "Scan" && node.Target is not null ? $" on {node.Target}" : string.Empty);
            lines.Add(indent + head);
            if (node.Operator == "Sort" && node.Detail is not null)
            {
                lines.Add($"{detailIndent}Sort Key: {node.Detail}");
            }
            else if (node.Operator == "Aggregate" && node.Detail is not null)
            {
                lines.Add($"{detailIndent}Group Key: {node.Detail}");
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

    private static string NodeType(QueryPlanNode node) => node.Operator switch
    {
        "Scan" => node.Target is null ? "Result" : "Seq Scan",
        "Join" => "Nested Loop",
        "Project" => "Result",
        var other => other,
    };
}
