// <copyright file="CreateIndexInclude.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;

/// <summary>
/// The <c>INCLUDE (…)</c> clause and the SQL Server index-kind keyword of <c>CREATE INDEX</c> (issue #931). Both storage
/// layouts read them through here, so the parser path (directory and page-based) and the single-file DDL path accept and
/// refuse the same spellings — the same reason <see cref="CreateIndexMethod"/> exists for <c>USING</c>.
/// </summary>
internal static class CreateIndexInclude
{
    /// <summary>The refusal of <c>CREATE CLUSTERED INDEX</c>, worded the same on both layouts.</summary>
    internal const string ClusteredNotSupported =
        "CREATE CLUSTERED INDEX is not supported: the declared primary key is the table's one ordered index; create the index as NONCLUSTERED.";

    /// <summary>
    /// The refusal of a filtered index — <c>CREATE [UNIQUE] INDEX … WHERE &lt;pred&gt;</c> (issue #936). The engine's
    /// indexes store every row, so a <c>WHERE</c> clause used to be dropped silently: a filtered <c>UNIQUE</c> index
    /// enforced uniqueness on rows SQLite and SQL Server exclude, and <c>PRAGMA index_list</c> reported
    /// <c>partial = 1</c> for an index that was not partial. Wording is shared by both layouts.
    /// </summary>
    /// <param name="indexName">The index the statement named.</param>
    /// <returns>The exception the statement fails with.</returns>
    internal static InvalidOperationException FilteredIndexNotSupported(string indexName) => new(
        $"Filtered indexes are not supported: index '{indexName}' was declared with WHERE; " +
        "drop the WHERE clause or create the index over all rows.");

    /// <summary>
    /// The <c>WITH ( … )</c> index options SQL Server scripts and scaffolders emit (issue #934). They are performance
    /// hints: the engine stores no index option, so each is accepted as a documented no-op. An option outside this list
    /// is refused by name instead of being dropped in silence. <c>DROP_EXISTING</c> is the one option that changes what
    /// the statement does (the declared definition is removed before the new one is registered).
    /// </summary>
    internal static readonly HashSet<string> IndexOptionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PAD_INDEX",
        "FILLFACTOR",
        "SORT_IN_TEMPDB",
        "STATISTICS_NORECOMPUTE",
        "STATISTICS_INCREMENTAL",
        "ONLINE",
        "ALLOW_ROW_LOCKS",
        "ALLOW_PAGE_LOCKS",
        "MAXDOP",
        "DATA_COMPRESSION",
        "OPTIMIZE_FOR_SEQUENTIAL_KEY",
        "IGNORE_DUP_KEY",
        "DROP_EXISTING",
    };

    /// <summary>The refusal of a <c>WITH ( … )</c> option the engine does not know (issue #934).</summary>
    /// <param name="option">The option name as the statement wrote it.</param>
    /// <returns>The exception the statement fails with.</returns>
    internal static InvalidOperationException WithOptionNotSupported(string option) => new(
        $"CREATE INDEX option {option} is not supported: the engine stores no index options; drop the option or use one " +
        "of PAD_INDEX, FILLFACTOR, SORT_IN_TEMPDB, STATISTICS_NORECOMPUTE, STATISTICS_INCREMENTAL, ONLINE, " +
        "ALLOW_ROW_LOCKS, ALLOW_PAGE_LOCKS, MAXDOP, DATA_COMPRESSION, OPTIMIZE_FOR_SEQUENTIAL_KEY, IGNORE_DUP_KEY or " +
        "DROP_EXISTING.");

    /// <summary>
    /// Reads the parenthesized identifier list that starts at <paramref name="openParen"/> — the key columns after the
    /// table name or the <c>INCLUDE</c> columns — as unquoted names. A quoted identifier (<c>"…"</c>, <c>[…]</c> or
    /// <c>`…`</c>) is skipped as one token, so a name that itself holds a <c>)</c> or a comma cannot end the list or split
    /// an item.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="openParen">The position of the opening parenthesis.</param>
    /// <param name="names">The identifier of every top-level item, unquoted.</param>
    /// <param name="closeParen">The position of the matching closing parenthesis.</param>
    /// <returns><see langword="true"/> when the parenthesis closed; <paramref name="names"/> is complete then.</returns>
    internal static bool TryReadIdentifierList(ReadOnlySpan<char> text, int openParen, out List<string> names, out int closeParen)
    {
        names = [];
        closeParen = -1;
        if (openParen < 0 || openParen >= text.Length || text[openParen] != '(')
        {
            return false;
        }

        for (int scan = openParen + 1; scan < text.Length;)
        {
            if (text[scan] == ')')
            {
                closeParen = scan;
                break;
            }

            if (text[scan] is '"' or '[' or '`'
                && SqlIdentifierScanner.TryReadIdentifier(text, scan, out _, out int quotedEnd))
            {
                scan = quotedEnd;
                continue;
            }

            scan++;
        }

        if (closeParen < 0)
        {
            return false;
        }

        foreach (var item in SqlInPredicate.SplitTopLevelComma(text[(openParen + 1)..closeParen].ToString()))
        {
            if (SqlIdentifierScanner.TryReadIdentifier(item.AsSpan(), 0, out int start, out int end))
            {
                var name = SqlIdentifierScanner.IdentifierText(item.AsSpan()[start..end]);
                if (name.Length > 0)
                {
                    names.Add(name);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Reads the trailing clauses of a <c>CREATE INDEX</c> after the key column list: <c>USING method</c> and
    /// <c>INCLUDE (…)</c>, each at most once, in either order. A method written after <c>INCLUDE</c> used to be skipped,
    /// so the index silently became a hash index instead of the one declared. A <c>WHERE</c> clause is refused with a
    /// named message instead of being dropped (issue #936).
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="afterColumns">The position just past the closing parenthesis of the key column list.</param>
    /// <param name="methodAlreadyRead">Whether a <c>USING</c> clause before the column list already named the method.</param>
    /// <param name="indexName">The index the statement named, for the <c>WHERE</c> refusal.</param>
    /// <param name="method">The method named after the column list, or <see langword="null"/> when there is none.</param>
    /// <param name="includedColumns">The <c>INCLUDE</c> columns in declaration order; empty when the clause is absent.</param>
    internal static void ReadTrailingClauses(
        ReadOnlySpan<char> text,
        int afterColumns,
        bool methodAlreadyRead,
        string indexName,
        out string? method,
        out List<string> includedColumns,
        out bool dropExisting)
    {
        method = null;
        includedColumns = [];
        dropExisting = false;
        var seenInclude = false;
        for (int cursor = afterColumns; cursor < text.Length;)
        {
            if (!methodAlreadyRead && method is null
                && CreateIndexMethod.TryRead(text, cursor, out var readMethod, out int afterUsing))
            {
                method = readMethod;
                cursor = afterUsing;
                continue;
            }

            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "INCLUDE", out int afterInclude))
            {
                if (seenInclude)
                {
                    throw new InvalidOperationException("CREATE INDEX has more than one INCLUDE clause");
                }

                seenInclude = true;
                cursor = ReadIncludeColumns(text, afterInclude, out includedColumns);
                continue;
            }

            // Issue #936: the engine's indexes hold every row, so a filter cannot be honoured. It used to be dropped in
            // silence - the index was created unfiltered and a filtered UNIQUE index then rejected rows the predicate
            // excludes. Refuse the statement instead, naming the index.
            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "WHERE", out _))
            {
                throw FilteredIndexNotSupported(indexName);
            }

            // Issue #934: SQL Server's index options. The allow-list is accepted as documented no-ops; any other option
            // is refused by name instead of being dropped in silence.
            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "WITH", out int afterWith))
            {
                cursor = ReadWithOptionList(text, afterWith, ref dropExisting);
                continue;
            }

            // Issue #934: ON [PRIMARY] / ON <filegroup> is a storage hint with no meaning here; ON ps(col) names a
            // partition scheme, which the engine cannot create.
            if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out int afterOn))
            {
                cursor = ReadStorageTarget(text, afterOn);
                continue;
            }

            break;
        }
    }

    /// <summary>
    /// Reads the parenthesized <c>WITH ( option = value [, …] )</c> list of a <c>CREATE INDEX</c> (issue #934) and
    /// returns the position just past its closing parenthesis. Every option must be in
    /// <see cref="IndexOptionNames"/>; <c>DROP_EXISTING = ON</c> is reported through <paramref name="dropExisting"/>.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="afterWith">The position just past the <c>WITH</c> keyword.</param>
    /// <param name="dropExisting">Set to <see langword="true"/> when <c>DROP_EXISTING = ON</c> was read.</param>
    /// <returns>The position just past the closing parenthesis.</returns>
    private static int ReadWithOptionList(ReadOnlySpan<char> text, int afterWith, ref bool dropExisting)
    {
        int openParen = SqlIdentifierScanner.SkipWhitespace(text, afterWith);
        if (openParen >= text.Length || text[openParen] != '(')
        {
            throw new InvalidOperationException("CREATE INDEX WITH requires an option list in parentheses");
        }

        int cursor = openParen + 1;
        while (true)
        {
            cursor = SqlIdentifierScanner.SkipWhitespace(text, cursor);
            if (cursor < text.Length && text[cursor] == ')')
            {
                return cursor + 1;
            }

            cursor = SqlIdentifierScanner.SkipWhitespace(text, ReadOptionAssignment(text, cursor, ref dropExisting));
            if (cursor >= text.Length)
            {
                throw new InvalidOperationException("CREATE INDEX WITH option list is not closed");
            }

            if (text[cursor] == ',')
            {
                cursor++;
                continue;
            }

            if (text[cursor] == ')')
            {
                return cursor + 1;
            }

            throw new InvalidOperationException(
                "CREATE INDEX WITH options are not separated by commas or the list is not closed");
        }
    }

    /// <summary>Reads one <c>option = value</c> of the <c>WITH</c> list; returns the position just past the value.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="cursor">The position of the option name.</param>
    /// <param name="dropExisting">Set to <see langword="true"/> when <c>DROP_EXISTING = ON</c> was read.</param>
    /// <returns>The position just past the option's value.</returns>
    private static int ReadOptionAssignment(ReadOnlySpan<char> text, int cursor, ref bool dropExisting)
    {
        if (!SqlIdentifierScanner.TryReadIdentifier(text, cursor, out int nameStart, out int nameEnd))
        {
            throw new InvalidOperationException("CREATE INDEX WITH has an unreadable option");
        }

        string option = SqlIdentifierScanner.IdentifierText(text[nameStart..nameEnd]).ToUpperInvariant();
        if (!IndexOptionNames.Contains(option))
        {
            throw WithOptionNotSupported(option);
        }

        cursor = SqlIdentifierScanner.SkipWhitespace(text, nameEnd);
        if (cursor >= text.Length || text[cursor] != '=')
        {
            throw new InvalidOperationException($"CREATE INDEX option {option} requires a value (=)");
        }

        cursor = SqlIdentifierScanner.SkipWhitespace(text, cursor + 1);
        if (!SqlIdentifierScanner.TryReadIdentifier(text, cursor, out int valueStart, out int valueEnd))
        {
            throw new InvalidOperationException($"CREATE INDEX option {option} has no value");
        }

        string value = SqlIdentifierScanner.IdentifierText(text[valueStart..valueEnd]);
        if (option == "DROP_EXISTING" && value.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            dropExisting = true;
        }

        return valueEnd;
    }

    /// <summary>Reads the parenthesized column list of an <c>INCLUDE</c> clause; returns the position just past it.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="afterInclude">The position just past the <c>INCLUDE</c> keyword.</param>
    /// <param name="columns">The included columns in declaration order.</param>
    /// <returns>The position just past the closing parenthesis.</returns>
    private static int ReadIncludeColumns(ReadOnlySpan<char> text, int afterInclude, out List<string> columns)
    {
        var openParen = SqlIdentifierScanner.SkipWhitespace(text, afterInclude);
        if (!TryReadIdentifierList(text, openParen, out columns, out int closeParen) || columns.Count == 0)
        {
            throw new InvalidOperationException("CREATE INDEX INCLUDE requires a column list in parentheses");
        }

        return closeParen + 1;
    }

    /// <summary>
    /// Reads the target of <c>ON [PRIMARY]</c> / <c>ON &lt;filegroup&gt;</c> after the key list (issue #934): a storage
    /// hint, accepted as a no-op — unless a column list follows it, which names a partition scheme the engine cannot
    /// create and is refused.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="afterOn">The position just past the <c>ON</c> keyword.</param>
    /// <returns>The position just past the target name.</returns>
    private static int ReadStorageTarget(ReadOnlySpan<char> text, int afterOn)
    {
        var start = SqlIdentifierScanner.SkipWhitespace(text, afterOn);
        if (!SqlIdentifierScanner.TryReadIdentifier(text, start, out _, out int end))
        {
            throw new InvalidOperationException("CREATE INDEX ON requires a filegroup name");
        }

        var next = SqlIdentifierScanner.SkipWhitespace(text, end);
        if (next < text.Length && text[next] == '(')
        {
            throw new InvalidOperationException(
                "CREATE INDEX ... ON <partition scheme>(column) is not supported: the engine has no partitioned tables " +
                "or partition schemes; use ON [PRIMARY] or omit the ON clause.");
        }

        return end;
    }

    /// <summary>
    /// Checks the <c>INCLUDE</c> columns of a <c>CREATE INDEX</c> (issue #931): every one is a visible column of the
    /// table, none is already a key column and none is repeated. Each accepted name is rewritten to the column's declared
    /// spelling, because key and include names are compared case-insensitively everywhere else.
    /// </summary>
    /// <param name="table">The table the index is declared on.</param>
    /// <param name="tableName">The table's name, as the statement wrote it.</param>
    /// <param name="indexName">The index name, as the statement wrote it.</param>
    /// <param name="keyColumns">The index's key columns.</param>
    /// <param name="includedColumns">The parsed <c>INCLUDE</c> columns, rewritten in place to their declared spelling.</param>
    internal static void Validate(
        ITable table, string tableName, string indexName, List<string> keyColumns, List<string> includedColumns)
    {
        if (includedColumns.Count == 0)
        {
            return;
        }

        var visible = SqlPragma.VisibleColumns(table);
        for (int i = 0; i < includedColumns.Count; i++)
        {
            var declared = visible.Find(column => column.Equals(includedColumns[i], StringComparison.OrdinalIgnoreCase));
            if (declared is null)
            {
                throw new InvalidOperationException($"INCLUDE column {includedColumns[i]} does not exist in table {tableName}");
            }

            if (keyColumns.Exists(column => column.Equals(declared, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Column {declared} is already a key column of index {indexName} and cannot be included");
            }

            if (includedColumns.FindIndex(0, i, column => column.Equals(declared, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                throw new InvalidOperationException(
                    $"Column {declared} is listed more than once in the INCLUDE clause of index {indexName}");
            }

            includedColumns[i] = declared;
        }
    }
}
