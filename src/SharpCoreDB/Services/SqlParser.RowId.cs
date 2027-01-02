// <copyright file="SqlParser.RowId.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Collections.Frozen;
using System.Text;

/// <summary>
/// SqlParser partial: SQLite's <c>rowid</c> (also <c>oid</c> and <c>_rowid_</c>). In a table with an
/// <c>INTEGER PRIMARY KEY</c> that column is the rowid, so each of the three names reads it:
/// <c>SELECT rowid FROM t</c>, <c>WHERE rowid = 2</c>, <c>ORDER BY t.rowid</c>, <c>DELETE FROM t WHERE rowid = 1</c>.
/// The statement readers did not know these names: a select item was refused ("no such column: rowid"), a WHERE
/// condition read NULL, so it matched no row, and an UPDATE or DELETE by rowid changed nothing without an error.
/// </summary>
/// <remarks>
/// A table without an INTEGER PRIMARY KEY has no integer row identifier in either storage layout (directory storage
/// keys such a table by a hidden ULID column), so a rowid there is refused with an error naming the table, rather
/// than answering NULL. When the table was created with <c>SqliteRowIdMode.VirtualInteger</c>, its schema holds
/// the persisted hidden integer column <c>__scdb_vrowid</c> and the rowid names resolve to that column instead.
/// </remarks>
public partial class SqlParser
{
    /// <summary>Resolves rowid, oid and _rowid_ to the column that holds the rowid, and splits the statement again.</summary>
    private void ResolveRowIdNames(ref string sql, ref string[] parts)
    {
        if (DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.Postgres)
        {
            // PostgreSQL has no SQLite rowid names; leave them unrewritten so they resolve as ordinary (missing)
            // columns / file a PostgreSQL-worded error rather than silently mapping to the hidden ULID.
            return;
        }

        if (parts.Length == 0 ||
            !(parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("REPLACE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
              parts[0].Equals("DELETE", StringComparison.OrdinalIgnoreCase)) ||
            !(sql.Contains("rowid", StringComparison.OrdinalIgnoreCase) || sql.Contains("oid", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var rewritten = ResolveRowIdNames(sql, this.tables);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>
    /// Writes each rowid name in <paramref name="sql"/> as the column that holds the rowid of the table it reads: its
    /// INTEGER PRIMARY KEY, or the hidden virtual rowid column of a keyless table in VirtualInteger mode. The result column
    /// takes the key column's name, as SQLite names it (<c>SELECT rowid FROM k</c> answers a column id); a hidden
    /// column keeps the name the statement used.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="tables">The database's tables.</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when it names no rowid.</returns>
    /// <exception cref="InvalidOperationException">
    /// A rowid of a table without an integer rowid, or an unqualified rowid with more than one table in scope.
    /// </exception>
    internal static string ResolveRowIdNames(string sql, Dictionary<string, ITable> tables)
    {
        List<(string Name, ITable Table)>? sources = null;
        HashSet<string>? aliases = null;
        StringBuilder? rewritten = null;
        int copied = 0;
        foreach (var token in IdentifierTokens(sql))
        {
            if (ResolveRowIdToken(sql, token, tables, ref sources) is not { } replacement)
            {
                continue;
            }

            rewritten ??= new StringBuilder(sql.Length + 16);
            rewritten.Append(sql, copied, token.Start - copied).Append(Spell(replacement.KeyColumn, '\0'));
            if (NeedsRowIdAlias(sql, token, replacement.Name, replacement.KeyColumn, ref aliases))
            {
                // The result column is named as the statement wrote it (rowid, oid, _rowid_), never by the storage name.
                // A second item of the same name (t.rowid, u.rowid) keeps the column's name: the engine refuses a
                // repeated alias, where SQLite would answer two columns named rowid.
                rewritten.Append(" AS ").Append(replacement.Name);
            }

            copied = token.End;
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    private static (string Name, string KeyColumn)? ResolveRowIdToken(
        string sql,
        IdentifierToken token,
        Dictionary<string, ITable> tables,
        ref List<(string Name, ITable Table)>? sources)
    {
        if (token.Quote != '\0' ||
            !IsRowIdName(sql, token) ||
            FollowsAsAlias(sql, token.Start) ||
            FollowsImplicitAlias(sql, token.Start))
        {
            return null;
        }

        int after = NextSignificant(sql, token.End);
        if (after < sql.Length && sql[after] is '(' or '.')
        {
            return null;
        }

        sources ??= StatementSources(sql, tables);
        var name = sql[token.Start..token.End];
        if (sources.Exists(s => s.Table.Columns.Contains(name, StringComparer.OrdinalIgnoreCase)) ||
            RowIdSource(sql, token, sources, name) is not { } source)
        {
            return null;
        }

        var keyColumn = IntegerPrimaryKey(source.Table);
        if (keyColumn is null &&
            !source.Table.Columns.Contains(
                Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                SqlScalarExpression.IsPostgresProfileActive || SqlScalarExpression.IsTSqlProfileActive
                    ? SqlErrors.NoSuchColumn(name)
                    : $"{name} is not available on table '{source.Name}': only a table with an INTEGER PRIMARY KEY has a rowid here");
        }

        return (name, keyColumn ?? Constants.PersistenceConstants.VirtualRowIdColumnName);
    }

    private static bool NeedsRowIdAlias(
        string sql,
        IdentifierToken token,
        string name,
        string keyColumn,
        ref HashSet<string>? aliases) =>
        Constants.PersistenceConstants.IsVirtualRowIdColumnName(keyColumn) &&
        IsBareSelectItem(sql, token) &&
        (aliases ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);

    private static bool IsRowIdName(string sql, IdentifierToken token)
    {
        var word = sql.AsSpan(token.Start, token.End - token.Start);
        return word.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("_rowid_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the word immediately before <paramref name="tokenStart"/> is <c>AS</c> (a select-list alias).</summary>
    private static bool FollowsAsAlias(string sql, int tokenStart)
    {
        int i = tokenStart - 1;
        while (i >= 0 && char.IsWhiteSpace(sql[i]))
        {
            i--;
        }

        int end = i + 1;
        while (i >= 0 && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i--;
        }

        int start = i + 1;
        return end - start == 2 &&
               sql.AsSpan(start, 2).Equals("AS", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether <paramref name="tokenStart"/> directly follows an expression in a select list, making the word an
    /// implicit column alias (<c>SELECT a.id oid</c>) rather than the SQLite rowid pseudo-column. A preceding
    /// keyword (SELECT, WHERE, BY, AND, …) or punctuation/operator (<c>,</c>, <c>.</c>, <c>(</c>, <c>=</c>) keeps
    /// the rowid reading.
    /// </summary>
    private static bool FollowsImplicitAlias(string sql, int tokenStart)
    {
        int i = tokenStart - 1;
        while (i >= 0 && char.IsWhiteSpace(sql[i]))
        {
            i--;
        }

        if (i < 0)
        {
            return false;
        }

        char previous = sql[i];
        if (!(char.IsLetterOrDigit(previous) || previous is '_' or ')' or ']' or '\'' or '"' or '`'))
        {
            return false;
        }

        if (char.IsLetterOrDigit(previous) || previous == '_')
        {
            int end = i + 1;
            while (i >= 0 && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
            {
                i--;
            }

            if (ImplicitAliasPrecedingKeywords.Contains(sql[(i + 1)..end]))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly FrozenSet<string> ImplicitAliasPrecedingKeywords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "SELECT", "DISTINCT", "ALL", "AS", "FROM", "WHERE", "AND", "OR", "NOT", "ON", "BY", "GROUP", "ORDER",
        "HAVING", "LIMIT", "OFFSET", "JOIN", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS", "NATURAL", "UNION",
        "EXCEPT", "INTERSECT", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "CASE", "WHEN", "THEN",
        "ELSE", "END", "IS", "NULL", "IN", "LIKE", "BETWEEN", "EXISTS", "RETURNING", "WITH", "USING", "OVER",
        "PARTITION", "ASC", "DESC", "CAST");

    /// <summary>
    /// The source a rowid name reads: the one its qualifier names, or the only one in scope. <see langword="null"/> when
    /// the qualifier names no table of the engine.
    /// </summary>
    /// <exception cref="InvalidOperationException">An unqualified rowid with more than one table in scope.</exception>
    private static (string Name, ITable Table)? RowIdSource(
        string sql, IdentifierToken token, List<(string Name, ITable Table)> sources, string name)
    {
        int before = PreviousSignificant(sql, token.Start);
        if (before >= 0 && sql[before] == '.')
        {
            int qualifierEnd = PreviousSignificant(sql, before) + 1;
            int qualifierStart = qualifierEnd;
            while (qualifierStart > 0 && IsWordChar(sql[qualifierStart - 1]))
            {
                qualifierStart--;
            }

            var qualifier = sql[qualifierStart..qualifierEnd];
            int match = sources.FindIndex(s => s.Name.Equals(qualifier, StringComparison.OrdinalIgnoreCase));
            return match < 0 ? null : sources[match];
        }

        var distinct = sources.Select(static s => s.Table).Distinct().ToList();
        return distinct.Count switch
        {
            0 => null,
            1 => sources[0],
            _ => throw new InvalidOperationException($"ambiguous column name: {name}"),
        };
    }

    /// <summary>
    /// The tables of the engine the statement reads or writes, each under the name the statement gives it: its own name,
    /// and its alias when it has one.
    /// </summary>
    private static List<(string Name, ITable Table)> StatementSources(string sql, Dictionary<string, ITable> tables)
    {
        var scanner = new SourceScanner(sql, tables);
        foreach (var token in IdentifierTokens(sql))
        {
            scanner.Read(token);
        }

        return scanner.Sources;
    }

    /// <summary>Words after which a statement names the table it reads or writes.</summary>
    private static readonly FrozenSet<string> SourceKeywords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, SqlConstants.FROM, "JOIN", "INTO", "UPDATE");

    /// <summary>Reads, a token at a time, the tables a statement names and the aliases it gives them.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="tables">The database's tables.</param>
    private sealed class SourceScanner(string sql, Dictionary<string, ITable> tables)
    {
        private ITable? pending;
        private int pendingEnd;
        private bool expectSource;
        private bool inSourceList;

        /// <summary>Gets the tables read so far, each under its own name and under its alias.</summary>
        internal List<(string Name, ITable Table)> Sources { get; } = [];

        /// <summary>Reads the next token of the statement.</summary>
        internal void Read(IdentifierToken token)
        {
            var word = token.Quote == '\0' ? sql[token.Start..token.End] : Unquote(sql, token);
            bool keyword = token.Quote == '\0' && StructuralKeywords.Contains(word);
            if (pending is { } table && TakeAlias(token, word, keyword, table))
            {
                return;
            }

            pending = null;
            if (keyword && SourceKeywords.Contains(word))
            {
                expectSource = true;
                inSourceList = word.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase);
                return;
            }

            if (keyword && FromListEnds.Contains(word))
            {
                inSourceList = false;
            }

            TakeSource(token, word);
        }

        /// <summary>
        /// Whether the token is the alias of the table just read (<c>FROM t x</c>, <c>FROM t AS x</c>), which is then
        /// added, or the AS before it.
        /// </summary>
        private bool TakeAlias(IdentifierToken token, string word, bool keyword, ITable table)
        {
            if (keyword)
            {
                return word.Equals("AS", StringComparison.OrdinalIgnoreCase);
            }

            if (!IsAliasGap(sql.AsSpan(pendingEnd, token.Start - pendingEnd)))
            {
                return false;
            }

            Sources.Add((word, table));
            pending = null;
            return true;
        }

        /// <summary>Adds the token's table when the token is where a statement names one.</summary>
        private void TakeSource(IdentifierToken token, string word)
        {
            int before = PreviousSignificant(sql, token.Start);
            bool listed = inSourceList && before >= 0 && sql[before] == ',';
            if ((expectSource || listed) && tables.TryGetValue(word, out var table) && table is DataStructures.Table or SingleFileTable)
            {
                Sources.Add((word, table));
                pending = table;
                pendingEnd = token.End;
            }

            expectSource = false;
        }
    }

    /// <summary>Whether the text between a table and the next name makes that name its alias: nothing, or AS.</summary>
    private static bool IsAliasGap(ReadOnlySpan<char> gap)
    {
        gap = gap.Trim();
        return gap.IsEmpty || gap.Equals("AS", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="text"/> names a hidden storage column the table actually holds.</summary>
    /// <param name="table">The table.</param>
    /// <param name="text">A SQL fragment, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when hidden columns must be materialised for this query.</returns>
    private static bool MentionsHiddenStorageColumn(ITable table, string? text) =>
        !string.IsNullOrEmpty(text) &&
        ((HasInternalRowId(table) &&
          text.Contains(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase)) ||
         (text.Contains(Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase) &&
          HasVirtualRowIdColumn(table)));

    /// <summary>
    /// Whether a real storage table (not a strict ITable test double) has the hidden ULID row id. Only the two
    /// concrete storage types are asked; reading <c>HasInternalRowId</c> on an arbitrary mock is an unexpected call.
    /// </summary>
    internal static bool HasInternalRowId(ITable table) =>
        table is Table or SingleFileTable && table.HasInternalRowId;

    /// <summary>
    /// Whether a real storage table carries the persisted hidden virtual rowid column. Test doubles (strict mocks)
    /// are never asked for their column list here.
    /// </summary>
    internal static bool HasVirtualRowIdColumn(ITable table) =>
        table is Table or SingleFileTable &&
        table.Columns.Contains(Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads rows for a query path that evaluates SQL text itself (aggregates, joins, RETURNING). Hidden storage
    /// columns are materialised when the statement names them, and stripped as usual otherwise.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="where">Optional WHERE clause.</param>
    /// <param name="text">Other SQL text that may name a hidden column (the SELECT list).</param>
    /// <param name="noEncrypt">Whether to bypass encryption.</param>
    /// <returns>The matching rows.</returns>
    private static List<Dictionary<string, object>> SelectIncludingHiddenIfRequested(
        ITable table, string? where, string? text, bool noEncrypt)
    {
        if (!MentionsHiddenStorageColumn(table, text) && !MentionsHiddenStorageColumn(table, where))
        {
            return table.Select(where, orderBy: null, asc: true, noEncrypt);
        }

        return table switch
        {
            Table concrete => concrete.SelectIncludingRowId(where, orderBy: null, asc: true, noEncrypt),
            SingleFileTable singleFile => singleFile.SelectIncludingRowId(where, orderBy: null, asc: true, noEncrypt),
            _ => table.Select(where, orderBy: null, asc: true, noEncrypt),
        };
    }

    /// <summary>Whether <paramref name="name"/> is a hidden internal storage column of <paramref name="table"/>.</summary>
    /// <param name="table">The table.</param>
    /// <param name="name">A column name.</param>
    /// <returns><see langword="true"/> for the injected ULID <c>_rowid</c> or the persisted virtual rowid column.</returns>
    internal static bool IsHiddenStorageColumn(ITable table, string name)
    {
        if (Constants.PersistenceConstants.IsInternalRowIdColumnName(name))
        {
            return HasInternalRowId(table);
        }

        return Constants.PersistenceConstants.IsVirtualRowIdColumnName(name) && HasVirtualRowIdColumn(table);
    }

    /// <summary>The number of hidden storage columns an INSERT without a column list must skip.</summary>
    /// <param name="table">The table.</param>
    /// <returns>0, 1 or 2.</returns>
    internal static int HiddenStorageColumnCount(ITable table)
    {
        return (HasInternalRowId(table) ? 1 : 0) + (HasVirtualRowIdColumn(table) ? 1 : 0);
    }

    /// <summary>
    /// Whether the rowid name at <paramref name="token"/> is a whole item of a select list with no alias of its own:
    /// <c>SELECT rowid, a</c>, <c>SELECT t.rowid</c> or <c>RETURNING rowid</c>, not <c>SELECT rowid + 1</c> or
    /// <c>SELECT rowid AS r</c>.
    /// </summary>
    private static bool IsBareSelectItem(string sql, IdentifierToken token)
    {
        int start = token.Start;
        int before = PreviousSignificant(sql, start);
        if (before >= 0 && sql[before] == '.')
        {
            // A qualified name: the item starts at its qualifier.
            int qualifierEnd = PreviousSignificant(sql, before) + 1;
            start = qualifierEnd;
            while (start > 0 && IsWordChar(sql[start - 1]))
            {
                start--;
            }

            before = PreviousSignificant(sql, start);
        }

        bool startsItem = before >= 0 && (sql[before] == ',' ||
            EndsWithWord(sql, before + 1, SqlConstants.SELECT) || EndsWithWord(sql, before + 1, "DISTINCT") ||
            EndsWithWord(sql, before + 1, "ALL") || EndsWithWord(sql, before + 1, "RETURNING"));
        int after = NextSignificant(sql, token.End);
        bool endsItem = after >= sql.Length || sql[after] == ',' || StartsWithWord(sql, after, SqlConstants.FROM);
        return startsItem && endsItem && InSelectList(sql, token);
    }

    /// <summary>
    /// Whether <paramref name="token"/> is in a select list: the nearest clause word before it, at its own parenthesis
    /// depth, is SELECT. A comma also separates the items of a VALUES row, a GROUP BY or an ORDER BY, none of which
    /// takes an alias.
    /// </summary>
    private static bool InSelectList(string sql, IdentifierToken token)
    {
        bool inSelect = false;
        foreach (var word in IdentifierTokens(sql))
        {
            if (word.Start >= token.Start)
            {
                break;
            }

            if (word.Quote != '\0' || word.Depth != token.Depth)
            {
                continue;
            }

            var text = sql.AsSpan(word.Start, word.End - word.Start);
            if (text.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
                text.Equals("RETURNING", StringComparison.OrdinalIgnoreCase))
            {
                inSelect = true;
            }
            else if (ClauseWords.Contains(text.ToString()))
            {
                inSelect = false;
            }
        }

        return inSelect;
    }

    /// <summary>Words that start a clause other than the select list.</summary>
    private static readonly FrozenSet<string> ClauseWords = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase, "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "VALUES", "SET", "LIMIT");

    /// <summary>The INTEGER PRIMARY KEY column of a table, which is its rowid, or <see langword="null"/> when it has none.</summary>
    private static string? IntegerPrimaryKey(ITable table)
    {
        var key = table.PrimaryKeyOrdinals;
        return key.Count == 1 && key[0] < table.Columns.Count && key[0] < table.ColumnTypes.Count &&
               table.ColumnTypes[key[0]] is DataType.Integer or DataType.Long
            ? table.Columns[key[0]]
            : null;
    }
}
