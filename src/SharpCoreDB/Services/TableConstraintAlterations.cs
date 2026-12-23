// <copyright file="TableConstraintAlterations.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;

/// <summary>
/// Applies <c>ALTER TABLE … ADD [CONSTRAINT name] CHECK (…)</c> and <c>ALTER TABLE … DROP CONSTRAINT name</c> to a
/// live table — one implementation for both storage layouts, so the two parsers cannot disagree about validating the
/// stored rows, resolving a declared name or keeping the parallel name list aligned with the expressions.
/// </summary>
internal static class TableConstraintAlterations
{
    /// <summary>
    /// Adds a table-level <c>CHECK</c> constraint. The rows already stored are validated first, as the standard
    /// requires: a constraint a stored row violates is refused and not added.
    /// </summary>
    /// <param name="table">The live table.</param>
    /// <param name="tableName">The table name, for error messages.</param>
    /// <param name="name">The declared constraint name, or <see langword="null"/> for an unnamed constraint.</param>
    /// <param name="expression">The expression text between the parentheses.</param>
    /// <exception cref="InvalidOperationException">The name is taken, or a stored row violates the expression.</exception>
    internal static void AddCheckConstraint(ITable table, string tableName, string? name, string expression)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);

        var names = RequireCheckNames(table, tableName);
        PadNames(names, table.TableCheckConstraints.Count);

        if (!string.IsNullOrWhiteSpace(name))
        {
            for (int i = 0; i < names.Count && i < table.TableCheckConstraints.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Constraint '{name}' already exists on table '{tableName}'.");
                }
            }
        }

        foreach (var row in table.Select(null, null, true, false))
        {
            if (!TypeConverter.EvaluateCheckConstraint(expression, row, table.ColumnTypes))
            {
                throw new InvalidOperationException(
                    $"Table CHECK constraint violation: {expression} (constraint '{name ?? "unnamed"}' on table '{tableName}')");
            }
        }

        table.TableCheckConstraints.Add(expression);
        names.Add(string.IsNullOrWhiteSpace(name) ? null : name);
    }

    /// <summary>
    /// Drops a table-level <c>CHECK</c> constraint by its declared name, or by the deterministic
    /// <c>CHECK:table:n</c> name an unnamed constraint is reported under.
    /// </summary>
    /// <param name="table">The live table.</param>
    /// <param name="tableName">The table name, for error messages and the deterministic scheme.</param>
    /// <param name="name">The constraint name.</param>
    /// <param name="ifExists">When true, an unknown name is a no-op instead of an error.</param>
    /// <exception cref="InvalidOperationException">The name matches no constraint and <paramref name="ifExists"/> is false.</exception>
    internal static void DropConstraint(ITable table, string tableName, string name, bool ifExists)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var names = RequireCheckNames(table, tableName);
        PadNames(names, table.TableCheckConstraints.Count);

        int index = -1;
        for (int i = 0; i < names.Count && i < table.TableCheckConstraints.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            index = ResolveDeterministicCheckIndex(tableName, name, table.TableCheckConstraints.Count);
        }

        if (index < 0)
        {
            if (DeclaredConstraintNames.FindKindByName(table, name) is { } kind)
            {
                // A declared UNIQUE / PRIMARY KEY / FOREIGN KEY name exists: say so, instead of claiming it does not.
                throw new InvalidOperationException(
                    $"Constraint '{name}' on table '{tableName}' is a {kind} constraint; ALTER TABLE ... DROP CONSTRAINT supports CHECK constraints only.");
            }

            if (ifExists)
            {
                return;
            }

            throw new InvalidOperationException($"Constraint '{name}' does not exist on table '{tableName}'.");
        }

        table.TableCheckConstraints.RemoveAt(index);
        if (index < names.Count)
        {
            names.RemoveAt(index);
        }
    }

    /// <summary>
    /// Gets the mutable name list of a table that models table-level check names, or <see langword="null"/> for any
    /// other <see cref="ITable"/> implementation (a test fake, which carries no real check list either).
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The live list, parallel to <see cref="ITable.TableCheckConstraints"/>.</returns>
    internal static List<string?>? TryGetCheckNames(ITable table) => table switch
    {
        Table concrete => concrete.TableCheckConstraintNames,
        SingleFileTable singleFile => singleFile.TableCheckConstraintNames,
        _ => null,
    };

    private static List<string?> RequireCheckNames(ITable table, string tableName) =>
        TryGetCheckNames(table)
        ?? throw new InvalidOperationException(
            $"Table '{tableName}' does not model table-level CHECK constraint names.");

    private static void PadNames(List<string?> names, int checkCount)
    {
        while (names.Count < checkCount)
        {
            names.Add(null);
        }
    }

    private static int ResolveDeterministicCheckIndex(string tableName, string name, int checkCount)
    {
        // TableConstraints reports an unnamed table CHECK as CHECK:<table>:<n> (1-based ordinal).
        var prefix = $"CHECK:{tableName}:";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        return int.TryParse(name.AsSpan(prefix.Length), out int ordinal) && ordinal >= 1 && ordinal <= checkCount
            ? ordinal - 1
            : -1;
    }
}
