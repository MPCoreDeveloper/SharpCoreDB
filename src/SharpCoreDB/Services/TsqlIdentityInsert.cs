using System.Globalization;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Services;

/// <summary>
/// Issue #940: the INSERT side of <c>SET IDENTITY_INSERT &lt;table&gt; ON|OFF</c>. Under the T-SQL profile an explicit
/// value for an <c>IDENTITY</c> column is refused unless the flag is on for that table in this session, with SQL
/// Server's own wording for the two cases (Msg 544 and Msg 8101); with the flag on, the identity counter moves past
/// every value written so an INSERT that omits the column continues the sequence instead of restarting it.
/// </summary>
internal static class TsqlIdentityInsert
{
    /// <summary>SQL Server Msg 544: a value for an identity column while the flag is off.</summary>
    /// <param name="tableName">The table the statement writes.</param>
    /// <returns>The refusal message.</returns>
    internal static string RefusalOff(string tableName) =>
        $"Cannot insert explicit value for identity column in table '{tableName}' when IDENTITY_INSERT is set to OFF.";

    /// <summary>SQL Server Msg 8101: a value for an identity column without a column list while the flag is on.</summary>
    /// <param name="tableName">The table the statement writes.</param>
    /// <returns>The refusal message.</returns>
    internal static string RefusalNeedsColumnList(string tableName) =>
        $"An explicit value for the identity column in table '{tableName}' can only be specified when a column list is used and IDENTITY_INSERT is ON.";

    /// <summary>
    /// Checks every row's value at the identity column's position: refused when the flag is off (Msg 544), refused
    /// when the flag is on but the statement named no columns (Msg 8101). A NULL is not a value here — the engine has
    /// no <c>DEFAULT</c> inside <c>VALUES</c>, so NULL is how a positional row asks for the generated key.
    /// </summary>
    /// <param name="tableName">The table the statement writes.</param>
    /// <param name="identityOrdinal">The ordinal of the table's identity column.</param>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The columns the values go to, in order: the column list, or the implicit one.</param>
    /// <param name="rows">Each row's values in column order: parsed values, or the literal text of a VALUES row.</param>
    /// <param name="explicitColumnList">Whether the statement named its columns.</param>
    /// <param name="identityInsertOn">Whether <c>SET IDENTITY_INSERT</c> is on for this table in this session.</param>
    /// <returns>The highest whole number written into the identity column, or <see langword="null"/> for none.</returns>
    internal static long? CheckExplicitValues(
        string tableName,
        int identityOrdinal,
        ITable table,
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows,
        bool explicitColumnList,
        bool identityInsertOn)
    {
        string identityColumn = table.Columns[identityOrdinal];
        int position = -1;
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].Equals(identityColumn, StringComparison.OrdinalIgnoreCase))
            {
                position = i;
                break;
            }
        }

        if (position < 0)
        {
            return null;
        }

        long? highest = null;
        foreach (var row in rows)
        {
            if (position >= row.Count || IsNullish(row[position]))
            {
                continue;
            }

            if (!identityInsertOn)
            {
                throw new InvalidOperationException(RefusalOff(tableName));
            }

            if (!explicitColumnList)
            {
                throw new InvalidOperationException(RefusalNeedsColumnList(tableName));
            }

            if (WholeNumber(row[position]) is { } number && (highest is null || number > highest))
            {
                highest = number;
            }
        }

        return highest;
    }

    /// <summary>Moves the table's identity generator past <paramref name="value"/>, on either storage layout.</summary>
    /// <param name="table">The table the rows went into.</param>
    /// <param name="identityOrdinal">The ordinal of the identity column.</param>
    /// <param name="value">The highest explicit value written.</param>
    internal static void AdvanceCounter(ITable table, int identityOrdinal, long value)
    {
        switch (table)
        {
            case Table directory:
                directory.AdvanceAutoIncrementPast(identityOrdinal, value);
                break;
            case SingleFileTable single:
                // Single-file storage already keeps its generator above every key a row carries (ObserveAutoValues).
                single.ApplyAutoIncrementLastUsed(value);
                break;
        }
    }

    private static bool IsNullish(object? value) =>
        value is null
        or DBNull
        || (value is string text && (text.Length == 0 || text.Equals("NULL", StringComparison.OrdinalIgnoreCase)));

    private static long? WholeNumber(object? value) => value switch
    {
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        decimal d when d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue => (long)d,
        double d when d == Math.Truncate(d) && d >= long.MinValue && d <= long.MaxValue => (long)d,
        string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) => parsed,
        _ => null,
    };
}
