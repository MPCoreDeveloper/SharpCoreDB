// <copyright file="GeneratedColumnWrites.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

/// <summary>
/// The statement-level rule for computed generated columns (<c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>): a
/// user statement may not write one. SQLite refuses an INSERT whose column list names a generated column
/// (<c>cannot INSERT into generated column "total"</c>) and an UPDATE or upsert <c>DO UPDATE SET</c> that assigns one
/// (<c>cannot UPDATE generated column "total"</c>), and an INSERT without a column list supplies values for the other
/// columns only. PostgreSQL refuses the same statements with its own wording, and allows <c>SET total = DEFAULT</c>.
/// <para>
/// The check sits where a statement's column list or SET list is read, never in a table's own insert or update:
/// the engine copies whole rows internally (ALTER TABLE rewrites, renames, reloads, migrations), and those copies
/// recompute the value as before.
/// </para>
/// <para>
/// An identity column declared <c>GENERATED ALWAYS AS IDENTITY</c> follows PostgreSQL's rule, the only one there is
/// (SQLite has no identity columns): an INSERT may not give it a value unless it says <c>OVERRIDING SYSTEM VALUE</c>,
/// and an UPDATE may only set it to <c>DEFAULT</c>. A <c>BY DEFAULT</c> identity column takes any value.
/// </para>
/// </summary>
internal static class GeneratedColumnWrites
{
    /// <summary>The keyword PostgreSQL accepts as the value of a generated column (<c>SET total = DEFAULT</c>).</summary>
    private const string DefaultKeyword = "DEFAULT";

    /// <summary>Whether <paramref name="table"/> declares at least one computed generated column.</summary>
    /// <param name="table">The table.</param>
    /// <returns><see langword="true"/> when a column is computed.</returns>
    internal static bool HasGeneratedColumns(ITable table) =>
        GeneratedColumnEvaluator.AnyGenerated(table.GeneratedColumnExpressions);

    /// <summary>
    /// Whether a statement that writes <paramref name="table"/> must go through the checked statement path: the table
    /// has a computed column or a <c>GENERATED ALWAYS</c> identity column. The batch and parameter fast paths step
    /// aside for such a table.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns><see langword="true"/> when a statement may not write every column.</returns>
    internal static bool HasWriteRestrictedColumns(ITable table) => HasGeneratedColumns(table) || HasIdentityAlways(table);

    /// <summary>Whether <paramref name="table"/> declares a <c>GENERATED ALWAYS AS IDENTITY</c> column.</summary>
    /// <param name="table">The table.</param>
    /// <returns><see langword="true"/> when one column is an always-generated identity.</returns>
    internal static bool HasIdentityAlways(ITable table) =>
        table.ColumnGenerationKinds.Exists(static kind => kind == ColumnGenerationKind.IdentityAlways);

    /// <summary>Whether the column at <paramref name="ordinal"/> is declared <c>GENERATED ALWAYS AS IDENTITY</c>.</summary>
    /// <param name="table">The table.</param>
    /// <param name="ordinal">The column's position.</param>
    /// <returns><see langword="true"/> for an always-generated identity column.</returns>
    internal static bool IsIdentityAlways(ITable table, int ordinal) =>
        ColumnGenerationKind.At(table.ColumnGenerationKinds, ordinal) == ColumnGenerationKind.IdentityAlways;

    /// <summary>
    /// Reads and removes an INSERT's <c>OVERRIDING SYSTEM VALUE</c> clause from the text after its column list.
    /// <c>OVERRIDING USER VALUE</c> (PostgreSQL: ignore the values given for identity columns) is refused rather than
    /// skipped: it was read past, so the given values were stored, the opposite of what it asks for.
    /// </summary>
    /// <param name="rest">The text after the table name and column list; the clause is removed from it.</param>
    /// <returns><see langword="true"/> when the statement says <c>OVERRIDING SYSTEM VALUE</c>.</returns>
    /// <exception cref="NotSupportedException">The statement says <c>OVERRIDING USER VALUE</c>.</exception>
    internal static bool ReadOverridingSystemValue(ref string rest)
    {
        var match = OverridingClause.Match(rest);
        if (!match.Success)
        {
            return false;
        }

        if (match.Groups[1].Value.Equals("USER", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("INSERT … OVERRIDING USER VALUE is not supported; leave the identity column out of the column list instead.");
        }

        rest = rest[match.Length..];
        return true;
    }

    /// <summary>
    /// Refuses an INSERT that gives a <c>GENERATED ALWAYS</c> identity column a value: a row's value at the column's
    /// position, whether the column list names it or an INSERT without one reaches it. A NULL is not a value here: the
    /// engine has no <c>DEFAULT</c> inside <c>VALUES</c>, so NULL is how a positional row asks for the generated key.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The columns the values go to, in order: the column list, or the implicit one.</param>
    /// <param name="rows">Each row's values in column order: parsed values, or the literal text of a VALUES row.</param>
    /// <exception cref="InvalidOperationException">A row gives an always-generated identity column a value.</exception>
    internal static void ThrowIfInsertWritesIdentityAlways(
        ITable table, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<object?>> rows)
    {
        var identities = new List<(int Position, string Name)>();
        for (int i = 0; i < columns.Count; i++)
        {
            int ordinal = table.Columns.FindIndex(c => c.Equals(columns[i], StringComparison.OrdinalIgnoreCase));
            if (IsIdentityAlways(table, ordinal))
            {
                identities.Add((i, table.Columns[ordinal]));
            }
        }

        if (identities.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            foreach (var (position, name) in identities)
            {
                if (position < row.Count && !IsNullValue(row[position]))
                {
                    throw new InvalidOperationException(IdentityInsertRefusal(name));
                }
            }
        }
    }

    /// <summary>
    /// The declared name of the <c>GENERATED ALWAYS</c> identity column <paramref name="column"/> names, or
    /// <see langword="null"/>.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="column">The column as the statement spells it.</param>
    /// <returns>The declared column name, or <see langword="null"/>.</returns>
    internal static string? IdentityAlwaysColumnNamed(ITable table, string column)
    {
        int ordinal = OrdinalNamed(table, column);
        return IsIdentityAlways(table, ordinal) ? table.Columns[ordinal] : null;
    }

    /// <summary>PostgreSQL's message for an INSERT that gives a <c>GENERATED ALWAYS</c> identity column a value.</summary>
    /// <param name="column">The column's declared name.</param>
    /// <returns>The message.</returns>
    internal static string IdentityInsertRefusal(string column) =>
        $"cannot insert a non-DEFAULT value into column \"{column}\": it is an identity column defined as GENERATED ALWAYS (use OVERRIDING SYSTEM VALUE to override)";

    /// <summary>PostgreSQL's message for an UPDATE that assigns a <c>GENERATED ALWAYS</c> identity column.</summary>
    /// <param name="column">The column's declared name.</param>
    /// <returns>The message.</returns>
    internal static string IdentityUpdateRefusal(string column) =>
        $"column \"{column}\" can only be updated to DEFAULT: it is an identity column defined as GENERATED ALWAYS";

    /// <summary>Whether the column at <paramref name="ordinal"/> is a computed generated column.</summary>
    /// <param name="table">The table.</param>
    /// <param name="ordinal">The column's position.</param>
    /// <returns><see langword="true"/> when the column is computed.</returns>
    internal static bool IsGenerated(ITable table, int ordinal)
    {
        var expressions = table.GeneratedColumnExpressions;
        return ordinal >= 0 && ordinal < expressions.Count && !string.IsNullOrWhiteSpace(expressions[ordinal]);
    }

    /// <summary>
    /// The declared name of the generated column <paramref name="column"/> names (case-insensitively, quotes removed),
    /// or <see langword="null"/> when it names a plain column or no column.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="column">The column as the statement spells it.</param>
    /// <returns>The declared column name, or <see langword="null"/>.</returns>
    internal static string? GeneratedColumnNamed(ITable table, string column)
    {
        int ordinal = OrdinalNamed(table, column);
        return IsGenerated(table, ordinal) ? table.Columns[ordinal] : null;
    }

    /// <summary>The position of the column <paramref name="column"/> names (case-insensitively, quotes and a qualifier removed), or -1.</summary>
    private static int OrdinalNamed(ITable table, string column)
    {
        var name = SqlIdentifierScanner.IdentifierText(column.Trim().AsSpan());
        int dot = name.LastIndexOf('.');
        if (dot >= 0 && table.Columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)) < 0)
        {
            name = SqlIdentifierScanner.IdentifierText(name[(dot + 1)..].AsSpan());
        }

        return table.Columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The columns an INSERT without a column list writes, in table order: every column except the hidden storage
    /// columns and the generated ones, as SQLite's implicit column list.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="isHidden">Whether a column is a hidden storage column.</param>
    /// <returns>The writable columns.</returns>
    internal static List<string> ImplicitInsertColumns(ITable table, Func<string, bool> isHidden) =>
        [.. table.Columns.Where((column, ordinal) => !isHidden(column) && !IsGenerated(table, ordinal))];

    /// <summary>Refuses an INSERT whose column list names a generated column.</summary>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The statement's column list.</param>
    /// <param name="dialect">The effective SQL profile (chooses the message).</param>
    /// <exception cref="InvalidOperationException">A listed column is generated.</exception>
    internal static void ThrowIfInsertNamesGenerated(ITable table, IEnumerable<string> columns, SqlDialectKind dialect)
    {
        if (!HasGeneratedColumns(table))
        {
            return;
        }

        var generated = columns.Select(column => GeneratedColumnNamed(table, column)).FirstOrDefault(static name => name is not null);
        if (generated is not null)
        {
            throw new InvalidOperationException(InsertRefusal(generated, dialect));
        }
    }

    /// <summary>
    /// Refuses an UPDATE (or upsert <c>DO UPDATE</c>) that assigns a generated column; <c>SET total = DEFAULT</c> is
    /// allowed, as in PostgreSQL, and leaves the computed value in place.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="assignments">The SET list: column → value text.</param>
    /// <param name="dialect">The effective SQL profile (chooses the message).</param>
    /// <exception cref="InvalidOperationException">An assigned column is generated.</exception>
    internal static void ThrowIfUpdateSetsGenerated(
        ITable table, IEnumerable<KeyValuePair<string, string>> assignments, SqlDialectKind dialect)
    {
        if (!HasWriteRestrictedColumns(table))
        {
            return;
        }

        foreach (var column in assignments.Where(static assignment => !IsDefaultKeyword(assignment.Value)).Select(static assignment => assignment.Key))
        {
            if (GeneratedColumnNamed(table, column) is { } generated)
            {
                throw new InvalidOperationException(UpdateRefusal(generated, dialect));
            }

            if (IdentityAlwaysColumnNamed(table, column) is { } identity)
            {
                throw new InvalidOperationException(IdentityUpdateRefusal(identity));
            }
        }
    }

    /// <summary>
    /// Refuses the text after <c>SET</c> of an UPDATE when it assigns a generated column (see
    /// <see cref="ThrowIfUpdateSetsGenerated(ITable, IEnumerable{KeyValuePair{string, string}}, SqlDialectKind)"/>).
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="setList">The SET list without its WHERE clause.</param>
    /// <param name="dialect">The effective SQL profile (chooses the message).</param>
    /// <exception cref="InvalidOperationException">An assigned column is generated.</exception>
    internal static void ThrowIfUpdateSetsGenerated(ITable table, string setList, SqlDialectKind dialect)
    {
        if (!HasWriteRestrictedColumns(table))
        {
            return;
        }

        ThrowIfUpdateSetsGenerated(table, ReadAssignments(setList), dialect);
    }

    /// <summary>
    /// Refuses an INSERT without a column list that supplies more values than the table has writable columns, with
    /// SQLite's message (<c>table items has 3 columns but 5 values were supplied</c>). Only used for a table with a
    /// generated column, whose implicit column list leaves the generated columns out.
    /// </summary>
    /// <param name="tableName">The table name, for the message.</param>
    /// <param name="valueCount">The number of values a row carries.</param>
    /// <param name="columnCount">The number of writable columns.</param>
    /// <exception cref="InvalidOperationException">There are more values than columns.</exception>
    internal static void ThrowIfTooManyImplicitValues(string tableName, int valueCount, int columnCount)
    {
        if (valueCount > columnCount)
        {
            throw new InvalidOperationException(
                $"table {tableName} has {columnCount} columns but {valueCount} values were supplied");
        }
    }

    /// <summary>The message for an INSERT that names a generated column, in the profile's wording.</summary>
    /// <param name="column">The generated column's declared name.</param>
    /// <param name="dialect">The effective SQL profile.</param>
    /// <returns>The message.</returns>
    internal static string InsertRefusal(string column, SqlDialectKind dialect) => dialect == SqlDialectKind.Postgres
        ? $"cannot insert a non-DEFAULT value into column \"{column}\""
        : $"cannot INSERT into generated column \"{column}\"";

    /// <summary>The message for an UPDATE that assigns a generated column, in the profile's wording.</summary>
    /// <param name="column">The generated column's declared name.</param>
    /// <param name="dialect">The effective SQL profile.</param>
    /// <returns>The message.</returns>
    internal static string UpdateRefusal(string column, SqlDialectKind dialect) => dialect == SqlDialectKind.Postgres
        ? $"column \"{column}\" can only be updated to DEFAULT"
        : $"cannot UPDATE generated column \"{column}\"";

    private static readonly Regex OverridingClause = new(
        @"^\s*OVERRIDING\s+(SYSTEM|USER)\s+VALUE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsNullValue(object? value) =>
        value is null or DBNull || (value is string text && text.Trim().Equals("NULL", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether an assignment's value text is the <c>DEFAULT</c> keyword.</summary>
    /// <param name="value">The value text.</param>
    /// <returns><see langword="true"/> for <c>DEFAULT</c> in any case.</returns>
    internal static bool IsDefaultKeyword(string? value) =>
        value is not null && value.Trim().TrimEnd(';').Trim().Equals(DefaultKeyword, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<KeyValuePair<string, string>> ReadAssignments(string setList) =>
        SqlInPredicate.SplitTopLevelComma(setList)
            .Select(static clause => (Clause: clause, At: clause.IndexOf('=')))
            .Where(static pair => pair.At > 0)
            .Select(static pair => new KeyValuePair<string, string>(pair.Clause[..pair.At], pair.Clause[(pair.At + 1)..]));
}
