// <copyright file="AstExecutor.Values.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Linq;

/// <summary>
/// AstExecutor partial: standalone and derived <c>VALUES (…), (…)</c> query expressions.
/// </summary>
internal sealed partial class AstExecutor
{
    /// <summary>Evaluates a VALUES expression to rows named <c>column1</c>… (or the derived alias column list).</summary>
    /// <param name="values">The VALUES node.</param>
    /// <param name="outerRow">The enclosing row, for a correlated expression.</param>
    /// <returns>The evaluated rows.</returns>
    internal List<Dictionary<string, object>> ExecuteValues(
        ValuesNode values, Dictionary<string, object>? outerRow = null)
    {
        var rowContext = outerRow ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var names = ValuesColumnNames(values, aliases: null);
        int width = names.Count;
        var rows = new List<Dictionary<string, object>>(values.Rows.Count);
        foreach (var tuple in values.Rows)
        {
            if (tuple.Count != width)
            {
                throw new InvalidOperationException("All VALUES rows must have the same number of columns.");
            }

            var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < width; i++)
            {
                row[names[i]] = EvaluateExpression(tuple[i], rowContext) ?? DBNull.Value;
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>The column names of a VALUES expression: its alias list when present, otherwise <c>column1</c>…</summary>
    /// <param name="values">The VALUES node.</param>
    /// <param name="aliases">The derived table's column alias list, when present.</param>
    /// <returns>The column names in order.</returns>
    internal static List<string> ValuesColumnNames(ValuesNode values, IReadOnlyList<string>? aliases)
    {
        if (aliases is { Count: > 0 })
        {
            return [.. aliases];
        }

        int width = values.Rows.Count > 0 ? values.Rows[0].Count : 0;
        return [.. Enumerable.Range(1, width).Select(static i => $"column{i}")];
    }
}