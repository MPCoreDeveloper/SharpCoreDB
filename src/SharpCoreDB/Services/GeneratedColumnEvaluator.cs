// <copyright file="GeneratedColumnEvaluator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// Evaluates computed generated columns (<c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>, issue #789 item D2): one
/// evaluator for both storage layouts and for the INSERT and UPDATE paths. Every expression is evaluated over the
/// prospective row with the shared scalar evaluator and coerced to its column's type, so a generated value is stored
/// exactly like a written one (<c>STORED</c> and <c>VIRTUAL</c> share this model — the value is computed on every write).
/// </summary>
internal static class GeneratedColumnEvaluator
{
    /// <summary>
    /// Whether any column has a generated expression. The list carries one entry per column, null for a plain column,
    /// so its length says nothing: every table created through SQL, loaded from disk or built with <c>AddColumn</c>
    /// has one entry per column, and a length test sent every UPDATE of such a table through the per-row copy and
    /// evaluation that only computed columns need.
    /// </summary>
    /// <param name="expressions">The generated expressions, one per column (null = plain column).</param>
    /// <returns><see langword="true"/> when at least one column is computed.</returns>
    internal static bool AnyGenerated(List<string?> expressions)
    {
        foreach (var expression in expressions)
        {
            if (!string.IsNullOrWhiteSpace(expression))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes every generated column of <paramref name="columns"/> into <paramref name="row"/>.
    /// </summary>
    /// <param name="columns">The table's column names.</param>
    /// <param name="expressions">The generated expressions, parallel to <paramref name="columns"/> (null = plain column).</param>
    /// <param name="columnTypes">The column types, parallel to <paramref name="columns"/>.</param>
    /// <param name="row">The row to read sources from and write the computed values into.</param>
    /// <exception cref="InvalidOperationException">An expression cannot be parsed or evaluated.</exception>
    internal static void Apply(
        IReadOnlyList<string> columns,
        List<string?> expressions,
        List<DataType> columnTypes,
        Dictionary<string, object> row)
    {
        for (int i = 0; i < expressions.Count && i < columns.Count; i++)
        {
            var expression = expressions[i];
            if (string.IsNullOrWhiteSpace(expression))
            {
                continue;
            }

            if (!SqlScalarExpression.TryParse(expression, out var node))
            {
                throw new InvalidOperationException(
                    $"Unsupported GENERATED expression for column '{columns[i]}': {expression}");
            }

            object? value;
            try
            {
                value = SqlScalarExpression.Evaluate(node, row);
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Failed to evaluate the GENERATED expression for column '{columns[i]}': {expression}", ex);
            }

            row[columns[i]] = TypeConverter.CoerceToType(value, columnTypes[i]);
        }
    }
}
