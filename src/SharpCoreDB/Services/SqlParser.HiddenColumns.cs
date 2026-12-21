// <copyright file="SqlParser.HiddenColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: the engine's hidden columns, the ULID <c>_rowid</c> and, under
/// <see cref="SqliteRowIdMode.VirtualInteger"/>, the virtual integer rowid <c>__scdb_vrowid</c> of a keyless table (see
/// <see cref="PersistenceConstants.IsHiddenInternalColumnName"/>). A table read leaves them out unless the
/// statement names one; a statement that does (<c>WHERE rowid = 2</c>, <c>ORDER BY rowid</c>, <c>max(rowid)</c>) reads
/// them, and its projection removes those the select list does not ask for, so <c>SELECT *</c> never shows them.
/// </summary>
public partial class SqlParser
{
    /// <summary>Whether the statement being run names a hidden column, so its table reads keep them.</summary>
    private bool _readsHiddenColumns;

    /// <summary>
    /// Whether <paramref name="text"/> names a hidden column. Both names start with <c>_rowid</c>, which SQLite's own
    /// <c>_rowid_</c> does too: reading a hidden column a statement then does not use costs only the read.
    /// </summary>
    internal static bool MentionsHiddenColumn(string? text) =>
        text is not null &&
        (text.Contains(PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase) ||
         text.Contains(PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A table's rows with its hidden columns kept. Only the two storage types are asked: any other
    /// <see cref="ITable"/> (a test double) is read with <see cref="ITable.Select(string?, string?, bool, bool)"/>.
    /// </summary>
    internal static List<Dictionary<string, object>> SelectWithHiddenColumns(
        ITable table, string? where, string? orderBy, bool asc, bool noEncrypt) => table switch
        {
            Table concrete => concrete.SelectIncludingRowId(where, orderBy, asc, noEncrypt),
            SingleFileTable singleFile => singleFile.SelectIncludingRowId(where, orderBy, asc, noEncrypt),
            _ => table.Select(where, orderBy, asc, noEncrypt),
        };

    /// <summary>
    /// Takes out of each projected row the hidden columns the select list does not name: they were read for WHERE or
    /// ORDER BY, or a <c>*</c> carried them.
    /// </summary>
    private static void RemoveUnnamedHiddenColumns(List<Dictionary<string, object>> rows, string selectClause)
    {
        bool keepUlid = NamesWord(selectClause, PersistenceConstants.InternalRowIdColumnName);
        bool keepInteger = NamesWord(selectClause, PersistenceConstants.VirtualRowIdColumnName);
        if (keepUlid && keepInteger)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (!keepUlid)
            {
                row.Remove(PersistenceConstants.InternalRowIdColumnName);
            }

            if (!keepInteger)
            {
                row.Remove(PersistenceConstants.VirtualRowIdColumnName);
            }
        }
    }

    /// <summary>
    /// The column whose value an INSERT leaves as <c>last_insert_rowid()</c>: the virtual integer rowid of a keyless table
    /// in VirtualInteger mode, else the first INTEGER column (the table's INTEGER PRIMARY KEY in the usual layout), else -1.
    /// </summary>
    private static int LastInsertRowIdColumn(ITable table)
    {
        int hidden = table.Columns.IndexOf(PersistenceConstants.VirtualRowIdColumnName);
        if (hidden >= 0)
        {
            return hidden;
        }

        for (int i = 0; i < table.ColumnTypes.Count; i++)
        {
            if (table.ColumnTypes[i] is DataType.Integer or DataType.Long)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Takes the hidden columns, bare or qualified (<c>t._rowid</c>), out of each row of a <c>*</c> projection.</summary>
    private static void RemoveHiddenKeys(List<Dictionary<string, object>> rows)
    {
        List<string>? hidden = null;
        foreach (var row in rows)
        {
            hidden?.Clear();
            foreach (var key in row.Keys)
            {
                int dot = key.LastIndexOf('.');
                if (PersistenceConstants.IsHiddenInternalColumnName(dot < 0 ? key : key[(dot + 1)..]))
                {
                    (hidden ??= []).Add(key);
                }
            }

            if (hidden is null)
            {
                continue;
            }

            foreach (var key in hidden)
            {
                row.Remove(key);
            }
        }
    }

    /// <summary>
    /// Checks the integer rowid an INSERT sets itself, as SQLite's rowid is checked: a value already taken (by a stored row
    /// or an earlier row of the statement) is refused with <c>UNIQUE constraint failed: t.rowid</c>, NULL takes the next
    /// rowid, and a value that is not an integer is a datatype mismatch. A generated rowid needs no check: it is the
    /// highest rowid in use plus one, which no row holds.
    /// </summary>
    private sealed class RowIdGuard(string tableName, ITable table)
    {
        private HashSet<long>? _taken;

        /// <summary>A guard for an INSERT whose column list names the integer rowid, else <see langword="null"/>.</summary>
        internal static RowIdGuard? For(string tableName, ITable table, List<string>? insertColumns) =>
            insertColumns is not null &&
            insertColumns.Exists(static c => c.Equals(PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase))
                ? new RowIdGuard(tableName, table)
                : null;

        /// <summary>Gets the name of the table, for the constraint message.</summary>
        internal string TableName => tableName;

        /// <summary>
        /// Claims the rowid <paramref name="row"/> sets, or answers the rowid when another row holds it. A NULL rowid is
        /// taken out of the row, which then takes the next one.
        /// </summary>
        /// <returns>The rowid a stored or earlier row already holds, or <see langword="null"/> when it was free.</returns>
        /// <exception cref="InvalidOperationException">The rowid is not an integer.</exception>
        internal long? Claim(Dictionary<string, object> row)
        {
            var key = row.Keys.FirstOrDefault(static k => k.Equals(PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase));
            if (key is null)
            {
                return null;
            }

            var value = row[key];
            if (value is null or DBNull)
            {
                row.Remove(key);
                return null;
            }

            long rowId = ToRowId(value);
            row.Remove(key);
            row[PersistenceConstants.VirtualRowIdColumnName] = rowId;
            return Taken().Add(rowId) ? null : rowId;
        }

        /// <summary>The rowids in use: the stored rows', read once, and those the statement has claimed.</summary>
        private HashSet<long> Taken()
        {
            if (_taken is not null)
            {
                return _taken;
            }

            _taken = [];
            foreach (var stored in SelectWithHiddenColumns(table, where: null, orderBy: null, asc: true, noEncrypt: false))
            {
                if (stored.TryGetValue(PersistenceConstants.VirtualRowIdColumnName, out var id) && id is not null and not DBNull)
                {
                    _taken.Add(Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            return _taken;
        }
    }

    /// <summary>
    /// Claims the rowid an INSERT row sets and, when a stored row holds it, applies the statement's conflict clause to
    /// that row, found by its rowid (a table without a key has no other handle in single-file storage): OR IGNORE and
    /// DO NOTHING skip the new row, OR REPLACE deletes the stored one, DO UPDATE updates it. Without a clause, or with
    /// an ON CONFLICT target that is not the rowid, the INSERT is refused as SQLite refuses it.
    /// </summary>
    /// <returns><see langword="true"/> when the row is not to be inserted (skipped, or the stored row updated).</returns>
    /// <exception cref="InvalidOperationException">The rowid is taken and nothing resolves the conflict.</exception>
    private static bool ResolveRowIdConflict(
        RowIdGuard guard,
        string tableName,
        ITable table,
        Dictionary<string, object> row,
        InsertConflictPolicy conflictPolicy,
        InsertOnConflictClause? onConflict,
        out Dictionary<string, object>? updatedRow)
    {
        updatedRow = null;
        if (guard.Claim(row) is not { } rowId)
        {
            return false;
        }

        var where = $"{PersistenceConstants.VirtualRowIdColumnName} = {rowId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        if (TargetsRowId(onConflict))
        {
            return onConflict!.Action == InsertOnConflictAction.DoNothing ||
                ApplyRowIdDoUpdate(tableName, table, where, row, onConflict, out updatedRow);
        }

        if (onConflict is null && conflictPolicy == InsertConflictPolicy.Ignore)
        {
            return true;
        }

        if (onConflict is null && conflictPolicy == InsertConflictPolicy.Replace)
        {
            table.Delete(where);
            return false;
        }

        throw new InvalidOperationException($"UNIQUE constraint failed: {guard.TableName}.rowid");
    }

    private static bool TargetsRowId(InsertOnConflictClause? onConflict) =>
        onConflict is not null &&
        (onConflict.TargetColumns.Count == 0 ||
         onConflict.TargetColumns.Exists(static c =>
             c.Equals(PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase) || IsRowIdName(c)));

    private static bool ApplyRowIdDoUpdate(
        string tableName,
        ITable table,
        string where,
        Dictionary<string, object> row,
        InsertOnConflictClause onConflict,
        out Dictionary<string, object>? updatedRow)
    {
        updatedRow = null;
        var existing = SelectWithHiddenColumns(table, where, orderBy: null, asc: true, noEncrypt: false);
        if (existing.Count == 0 ||
            DoUpdateValues(tableName, table, existing[0], row, onConflict.Assignments, onConflict.Where) is not { } updates)
        {
            return true;
        }

        if (updates.Count > 0)
        {
            table.Update(where, updates);
        }

        var stored = SelectWithHiddenColumns(table, where, orderBy: null, asc: true, noEncrypt: false);
        updatedRow = stored.Count > 0 ? stored[0] : existing[0];
        return true;
    }

    /// <summary>
    /// Checks an UPDATE that sets the integer rowid before it changes anything, as SQLite checks it: row by row in rowid
    /// order, each new rowid against every rowid in use at that moment, so <c>SET rowid = rowid + 1</c> over rows 1 and 2
    /// is refused (row 1 meets row 2) while <c>SET rowid = rowid + 10</c> is not. NULL, or a value that is not an
    /// integer, is a datatype mismatch.
    /// </summary>
    /// <exception cref="InvalidOperationException">A new rowid is taken, or is not an integer.</exception>
    private static void ThrowIfRowIdUpdateConflicts(string tableName, ITable table, string setList, string? whereClause)
    {
        if (!MentionsHiddenColumn(setList) || !table.Columns.Contains(PersistenceConstants.VirtualRowIdColumnName))
        {
            return;
        }

        if (RowIdSetExpression(setList) is not { } expression || !SqlScalarExpression.TryParse(expression, out var node))
        {
            return;
        }

        var where = string.IsNullOrWhiteSpace(whereClause) ? null : whereClause;
        var inUse = new HashSet<long>(
            SelectWithHiddenColumns(table, where: null, orderBy: null, asc: true, noEncrypt: false).Select(RowIdOf));
        var matched = SelectWithHiddenColumns(table, where, orderBy: null, asc: true, noEncrypt: false);
        matched.Sort(static (l, r) => RowIdOf(l).CompareTo(RowIdOf(r)));
        foreach (var row in matched)
        {
            ThrowIfRowIdUpdateTake(row, node, inUse, tableName);
        }
    }

    private static string? RowIdSetExpression(string setList)
    {
        string? expression = null;
        foreach (var assignment in SqlInPredicate.SplitTopLevelComma(setList))
        {
            int eq = assignment.IndexOf('=');
            if (eq > 0 && SqlIdentifierScanner.IdentifierText(assignment[..eq].Trim())
                    .Equals(PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase))
            {
                expression = assignment[(eq + 1)..].Trim();
            }
        }

        return expression;
    }

    private static void ThrowIfRowIdUpdateTake(
        Dictionary<string, object> row,
        SqlScalarExpression.Node node,
        HashSet<long> inUse,
        string tableName)
    {
        var value = SqlScalarExpression.Evaluate(node, row);
        long newRowId = value is null or DBNull ? throw new InvalidOperationException("datatype mismatch") : ToRowId(value);
        inUse.Remove(RowIdOf(row));
        if (!inUse.Add(newRowId))
        {
            throw new InvalidOperationException($"UNIQUE constraint failed: {tableName}.rowid");
        }
    }

    private static long RowIdOf(Dictionary<string, object> row) =>
        row.TryGetValue(PersistenceConstants.VirtualRowIdColumnName, out var id) && id is not null and not DBNull
            ? Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture)
            : 0;

    /// <summary>
    /// Reads a VALUES literal for the integer rowid: an integer, or a real that the rowid check then takes or refuses
    /// (<c>2.0</c> is rowid 2, <c>2.5</c> a datatype mismatch). Anything else is a datatype mismatch, as in SQLite, where
    /// the column's own type would have refused it with a parse error.
    /// </summary>
    /// <exception cref="InvalidOperationException">The literal is not a number.</exception>
    private static object? ParseRowIdLiteral(string literal)
    {
        try
        {
            return ParseInsertValue(literal, DataType.Long);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
        {
            try
            {
                return ParseInsertValue(literal, DataType.Real);
            }
            catch (Exception inner) when (inner is InvalidOperationException or FormatException or OverflowException)
            {
                // SQLite's message, with no inner exception: the column type's parse error is what it replaces.
                throw new InvalidOperationException("datatype mismatch");
            }
        }
    }

    /// <summary>A rowid value as an integer: an integer, or a real or text that is exactly one; otherwise a datatype mismatch.</summary>
    /// <exception cref="InvalidOperationException">The value is not an integer.</exception>
    internal static long ToRowId(object value)
    {
        switch (value)
        {
            case long l:
                return l;
            case int i:
                return i;
            case short or byte or sbyte or ushort or uint:
                return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            case double d when IsIntegralDouble(d):
                return (long)d;
            case decimal m when m == decimal.Truncate(m) && m >= long.MinValue && m <= long.MaxValue:
                return (long)m;
            case string s when long.TryParse(s.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed):
                return parsed;
            default:
                throw new InvalidOperationException("datatype mismatch");
        }
    }

    /// <summary>Whether a real value is an exact integer in the long range (2.0 is 2, 2.5 is not).</summary>
    private static bool IsIntegralDouble(double value) =>
        !double.IsNaN(value) &&
        !double.IsInfinity(value) &&
        value >= long.MinValue &&
        value < 9.2233720368547758e18 &&
        Math.Abs(value - Math.Truncate(value)) < 1e-9;

    /// <summary>Whether <paramref name="text"/> contains <paramref name="word"/> as a whole word, case ignored.</summary>
    private static bool NamesWord(string text, string word)
    {
        int at = 0;
        while ((at = text.IndexOf(word, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = at + word.Length;
            if ((at == 0 || !IsWordChar(text[at - 1])) && (end == text.Length || !IsWordChar(text[end])))
            {
                return true;
            }

            at = end;
        }

        return false;
    }
}

/// <summary>AstExecutor partial: reads a table's hidden columns for a statement that names one.</summary>
internal sealed partial class AstExecutor
{
    /// <summary>Gets whether the statement names a hidden column, so its table reads keep them.</summary>
    internal bool ReadsHiddenColumns { get; init; }

    private static bool MentionsHiddenColumn(string? text) => SqlParser.MentionsHiddenColumn(text);
}
