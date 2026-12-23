// <copyright file="SharpCoreDBGeneratedColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using System;
using System.Collections.Generic;
using SharpCoreDB.Interfaces;

/// <summary>
/// The computed columns (<c>GENERATED ALWAYS AS (expr)</c>) of a table as the database declares them. The engine
/// refuses an INSERT that names one and an UPDATE that assigns one, as SQLite does, so SaveChanges leaves them out of
/// the statements it writes; the database computes them from the row.
/// </summary>
internal static class SharpCoreDBGeneratedColumns
{
    private static readonly Func<string, bool> None = static _ => false;

    /// <summary>Returns a test for whether a column of <paramref name="tableName"/> is computed.</summary>
    /// <param name="database">The open database.</param>
    /// <param name="tableName">The entity's table.</param>
    /// <returns>A predicate over column names (case-insensitive); always false for an unknown table.</returns>
    internal static Func<string, bool> Of(IDatabase database, string tableName)
    {
        if (!database.TryGetTable(tableName, out var table))
        {
            return None;
        }

        HashSet<string>? generated = null;
        var expressions = table.GeneratedColumnExpressions;
        for (int i = 0; i < expressions.Count && i < table.Columns.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(expressions[i]))
            {
                (generated ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(table.Columns[i]);
            }
        }

        return generated is null ? None : generated.Contains;
    }
}
