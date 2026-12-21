// <copyright file="Table.GeneratedColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System.Collections.Generic;
using SharpCoreDB.Services;

/// <summary>
/// Table partial for computed generated columns (<c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>, issue #789 item D2):
/// the INSERT and UPDATE hooks that evaluate the expressions over the row a statement leaves, shared by every write
/// path of the directory layout.
/// </summary>
public partial class Table
{
    /// <summary>Evaluates this table's computed columns into <paramref name="row"/>; a no-op when there are none.</summary>
    /// <param name="row">The row about to be stored.</param>
    private void ApplyGeneratedColumns(Dictionary<string, object> row)
    {
        if (GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions))
        {
            GeneratedColumnEvaluator.Apply(this.Columns, this.GeneratedColumnExpressions, this.ColumnTypes, row);
        }
    }

    /// <summary>
    /// Returns the per-row SET values with every computed column added, evaluated over the row as the statement leaves
    /// it; answers <paramref name="updates"/> unchanged when the table declares no computed column.
    /// </summary>
    /// <param name="row">The matched row before the statement.</param>
    /// <param name="updates">The statement's SET values.</param>
    /// <returns>The values to apply, including each computed column.</returns>
    private Dictionary<string, object> WithGeneratedColumns(Dictionary<string, object> row, Dictionary<string, object> updates)
    {
        if (!GeneratedColumnEvaluator.AnyGenerated(this.GeneratedColumnExpressions))
        {
            return updates;
        }

        var prospective = new Dictionary<string, object>(row, row.Comparer);
        foreach (var (column, value) in updates)
        {
            prospective[column] = value;
        }

        GeneratedColumnEvaluator.Apply(this.Columns, this.GeneratedColumnExpressions, this.ColumnTypes, prospective);

        var values = new Dictionary<string, object>(updates, updates.Comparer);
        for (int i = 0; i < this.GeneratedColumnExpressions.Count && i < this.Columns.Count; i++)
        {
            if (string.IsNullOrEmpty(this.GeneratedColumnExpressions[i]))
            {
                continue;
            }

            var column = this.Columns[i];
            if (prospective.TryGetValue(column, out var computed))
            {
                values[column] = computed;
            }
        }

        return values;
    }
}
