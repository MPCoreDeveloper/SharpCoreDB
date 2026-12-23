// <copyright file="SqlSetDefault.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using SharpCoreDB.Interfaces;

/// <summary>
/// The value of the <c>DEFAULT</c> keyword in an UPDATE's SET list (<c>UPDATE t SET col = DEFAULT</c>, and the same in
/// <c>ON CONFLICT … DO UPDATE SET</c>): what an INSERT that leaves the column out would store, as PostgreSQL defines it.
/// An identity, <c>AUTO</c> or <c>AUTOINCREMENT</c> column, and the <c>INTEGER PRIMARY KEY</c> that stands for the rowid,
/// takes the next value of the generator inserts draw from, so the counter moves on and the value survives a reopen; a
/// column with a <c>DEFAULT</c> clause takes that value or expression; any other column becomes NULL.
/// <para>
/// The keyword used to be read as a literal: an identity column got NULL (<c>Column 'id' cannot be NULL</c>, or a NULL
/// in a nullable identity column), and a TEXT column with <c>DEFAULT 'x'</c> stored the text <c>DEFAULT</c>.
/// </para>
/// <para>
/// One instance serves one statement. A generated value is drawn once per row and remembered by the row's primary key,
/// so the foreign-key check that runs before the write (<c>ON UPDATE CASCADE</c>) and the write itself see the same new
/// key.
/// </para>
/// </summary>
internal sealed class SqlSetDefault(ITable table)
{
    private Dictionary<(int Ordinal, string Key), object>? _drawn;

    /// <summary>Whether a SET value is the <c>DEFAULT</c> keyword.</summary>
    /// <param name="value">The value text of one assignment.</param>
    /// <returns><see langword="true"/> for <c>DEFAULT</c> in any case.</returns>
    internal static bool IsDefaultKeyword(string? value) => GeneratedColumnWrites.IsDefaultKeyword(value);

    /// <summary>Whether a parsed SET value is the <c>DEFAULT</c> keyword (the AST reads it as a bare name).</summary>
    /// <param name="expression">The parsed value of one assignment.</param>
    /// <returns><see langword="true"/> for an unqualified, unquoted <c>DEFAULT</c>.</returns>
    internal static bool IsDefaultExpression(ExpressionNode? expression) =>
        expression is ColumnReferenceNode { TableAlias: null, IsDoubleQuoted: false } reference &&
        IsDefaultKeyword(reference.ColumnName);

    /// <summary>
    /// Whether <c>SET col = DEFAULT</c> on the column at <paramref name="ordinal"/> is resolved here. A computed
    /// generated column is not: it keeps its expression, which the table evaluates over the new row.
    /// </summary>
    /// <param name="target">The table.</param>
    /// <param name="ordinal">The column's position.</param>
    /// <returns><see langword="true"/> when the keyword takes the column's default.</returns>
    internal static bool Applies(ITable target, int ordinal) =>
        ordinal >= 0 && ordinal < target.Columns.Count && !GeneratedColumnWrites.IsGenerated(target, ordinal);

    /// <summary>The default of the column at <paramref name="ordinal"/>, freshly drawn (a generated value moves the counter).</summary>
    /// <param name="target">The table.</param>
    /// <param name="ordinal">The column's position.</param>
    /// <returns>The value to store.</returns>
    internal static object Resolve(ITable target, int ordinal)
    {
        if (target is IColumnDefaultSource source)
        {
            return source.ResolveColumnDefault(ordinal);
        }

        return ordinal < target.DefaultValues.Count && target.DefaultValues[ordinal] is { } declared
            ? TypeConverter.CoerceToType(declared, target.ColumnTypes[ordinal])
            : DBNull.Value;
    }

    /// <summary>The per-row function a computed SET entry runs for <c>col = DEFAULT</c>.</summary>
    /// <param name="ordinal">The column's position.</param>
    /// <returns>The function.</returns>
    internal Func<Dictionary<string, object>, object?> For(int ordinal) => row => ValueFor(ordinal, row);

    /// <summary>
    /// The default of the column at <paramref name="ordinal"/> for <paramref name="row"/>: drawn on the first call for
    /// the row and answered again for the same row (by its primary key) after that.
    /// </summary>
    /// <param name="ordinal">The column's position.</param>
    /// <param name="row">The row as it was before the statement.</param>
    /// <returns>The value to store.</returns>
    internal object ValueFor(int ordinal, Dictionary<string, object> row)
    {
        if (!TryRowKey(row, out var key))
        {
            return Resolve(table, ordinal);
        }

        _drawn ??= [];
        if (!_drawn.TryGetValue((ordinal, key), out var value))
        {
            value = Resolve(table, ordinal);
            _drawn[(ordinal, key)] = value;
        }

        return value;
    }

    /// <summary>
    /// The default of a referenced key column for the foreign-key check before the write. Without a primary key the row
    /// cannot be matched to the write, which would draw a different value, so the statement is refused.
    /// </summary>
    /// <param name="column">The referenced column's name.</param>
    /// <param name="row">The parent row as it was before the statement.</param>
    /// <returns>The value the write will store.</returns>
    /// <exception cref="NotSupportedException">The table has no primary key.</exception>
    internal object ReferencedKeyValue(string column, Dictionary<string, object> row)
    {
        int ordinal = table.Columns.FindIndex(candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase));
        if (!TryRowKey(row, out _))
        {
            throw new NotSupportedException(
                $"SET {column} = DEFAULT on a column another table references needs a primary key on table '{table.Name}'.");
        }

        return ValueFor(ordinal, row);
    }

    private bool TryRowKey(Dictionary<string, object> row, out string key)
    {
        key = string.Empty;
        int pk = table.PrimaryKeyIndex;
        if (pk < 0 || pk >= table.Columns.Count || !row.TryGetValue(table.Columns[pk], out var value) || value is null or DBNull)
        {
            return false;
        }

        key = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return true;
    }
}
