// <copyright file="JoinColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using System;
using System.Collections.Generic;

/// <summary>
/// Resolves the column pairs of a NATURAL or USING join: which column of which left source equals which column of the
/// right source. Shared by the legacy join path and the AST executor so both answer the same join.
/// </summary>
internal static class JoinColumns
{
    /// <summary>One equality of a NATURAL or USING join: a left source's column and the right source's column.</summary>
    /// <param name="LeftAlias">The alias of the left source that owns the column.</param>
    /// <param name="LeftColumn">The left column's declared name.</param>
    /// <param name="RightColumn">The right column's declared name.</param>
    internal readonly record struct Pair(string LeftAlias, string LeftColumn, string RightColumn);

    /// <summary>
    /// The declared name of a column in <paramref name="columns"/> matching <paramref name="name"/>, or null. The
    /// internal row id column (<c>_rowid</c>) is not a column a join can match: directory storage lists it among its
    /// table's columns, and NATURAL JOIN was matching it (different row ids on each side, so nothing joined) and USING
    /// was comparing it too.
    /// </summary>
    /// <param name="columns">The columns to search.</param>
    /// <param name="name">The name to find, matched without case as SQLite matches column names.</param>
    /// <returns>The declared name, or <see langword="null"/> when no column has that name.</returns>
    internal static string? FindColumn(IReadOnlyList<string> columns, string name)
    {
        if (string.Equals(name, PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        for (int i = 0; i < columns.Count; i++)
        {
            if (!string.Equals(columns[i], PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(columns[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return columns[i];
            }
        }

        return null;
    }

    /// <summary>
    /// The equality pairs of a join: for NATURAL every column the right side shares with the joined left result (in the
    /// right table's column order; none when the two sides share no name, which makes the join a cross join), and for
    /// USING the named columns, each of which must exist on both sides as SQLite requires.
    /// </summary>
    /// <param name="isNatural">Whether the join is NATURAL.</param>
    /// <param name="usingColumns">The columns after USING, when the join names them.</param>
    /// <param name="leftSources">The sources merged into the left side so far, in join order.</param>
    /// <param name="rightColumns">The right source's columns.</param>
    /// <returns>The column pairs; empty only for a NATURAL join without a common column.</returns>
    /// <exception cref="InvalidOperationException">A USING column is not present on both sides.</exception>
    internal static List<Pair> Resolve(
        bool isNatural,
        IReadOnlyList<string> usingColumns,
        IReadOnlyList<(string Alias, IReadOnlyList<string> Columns)> leftSources,
        IReadOnlyList<string> rightColumns)
    {
        var pairs = new List<Pair>();
        if (isNatural)
        {
            foreach (var rightColumn in rightColumns)
            {
                foreach (var (alias, columns) in leftSources)
                {
                    var leftColumn = FindColumn(columns, rightColumn);
                    if (leftColumn is not null)
                    {
                        pairs.Add(new Pair(alias, leftColumn, rightColumn));
                        break;
                    }
                }
            }

            return pairs;
        }

        foreach (var requested in usingColumns)
        {
            var rightColumn = FindColumn(rightColumns, requested);
            string? leftAlias = null;
            string? leftColumn = null;
            foreach (var (alias, columns) in leftSources)
            {
                var match = FindColumn(columns, requested);
                if (match is not null)
                {
                    leftAlias = alias;
                    leftColumn = match;
                    break;
                }
            }

            if (rightColumn is null || leftColumn is null || leftAlias is null)
            {
                throw new InvalidOperationException(
                    $"cannot join using column {requested} - column not present in both tables");
            }

            pairs.Add(new Pair(leftAlias, leftColumn, rightColumn));
        }

        return pairs;
    }
}
