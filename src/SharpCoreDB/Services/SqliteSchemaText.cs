// <copyright file="SqliteSchemaText.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>
/// The <c>CREATE</c> text SQLite keeps in <c>sqlite_schema.sql</c>, and what <c>PRAGMA table_info</c> reads back from it.
/// <para>
/// SQLite stores each object's statement as written, normalised: the leading keywords become <c>CREATE TABLE</c>,
/// <c>CREATE [UNIQUE] INDEX</c>, <c>CREATE VIEW</c> or <c>CREATE TRIGGER</c>, <c>TEMP</c>, <c>IF NOT EXISTS</c> and a
/// schema prefix are dropped, and the text from the object's name on is kept verbatim. <c>ALTER TABLE</c> edits that
/// text in place, and <c>table_info</c> reports each column's declared type, <c>NOT NULL</c>, default text and primary
/// key position from it. This class does the same, so the two storages report the schema as SQLite does.
/// </para>
/// </summary>
internal static class SqliteSchemaText
{
    /// <summary>The keyword that starts a foreign key's referenced table.</summary>
    private const string ReferencesKeyword = "REFERENCES";

    private const string ConstraintKeyword = "CONSTRAINT";
    private const string PrimaryKeyword = "PRIMARY";
    private const string UniqueKeyword = "UNIQUE";
    private const string CheckKeyword = "CHECK";
    private const string TableKeyword = "TABLE";

    /// <summary>The words that end a column's declared type: the first word of a column constraint.</summary>
    private static readonly FrozenSet<string> ColumnConstraintWords = new[]
    {
        ConstraintKeyword, PrimaryKeyword, "NOT", "NULL", UniqueKeyword, CheckKeyword, "DEFAULT", "COLLATE", ReferencesKeyword, "GENERATED",
        "AS", "AUTOINCREMENT", "IDENTITY", "LOCALE",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The words that start a table constraint in a CREATE TABLE body.</summary>
    private static readonly FrozenSet<string> TableConstraintWords = new[]
    {
        ConstraintKeyword, PrimaryKeyword, UniqueKeyword, CheckKeyword, "FOREIGN",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kinds of object whose statement SQLite stores.</summary>
    private static readonly FrozenSet<string> ObjectKinds = new[]
    {
        TableKeyword, "INDEX", "VIEW", "TRIGGER",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The statement as SQLite stores it: <c>CREATE [UNIQUE] TABLE|INDEX|VIEW|TRIGGER</c>, then the text from the
    /// object's name to the last token. Null when the text is not such a statement.
    /// </summary>
    /// <param name="createSql">The statement as the caller wrote it.</param>
    /// <returns>The stored text, or <see langword="null"/>.</returns>
    internal static string? Normalize(string? createSql)
    {
        if (string.IsNullOrWhiteSpace(createSql))
        {
            return null;
        }

        var tokens = Tokenize(createSql);
        int i = 0;
        if (!IsWord(tokens, i, "CREATE"))
        {
            return null;
        }

        i++;
        if (IsWord(tokens, i, "TEMP") || IsWord(tokens, i, "TEMPORARY"))
        {
            i++;
        }

        bool unique = IsWord(tokens, i, UniqueKeyword);
        if (unique)
        {
            i++;
        }

        if (i >= tokens.Count || tokens[i].Kind != TokenKind.Word || !ObjectKinds.Contains(tokens[i].Text))
        {
            return null;
        }

        var kind = tokens[i].Text.ToUpperInvariant();
        i++;
        if (IsWord(tokens, i, "IF") && IsWord(tokens, i + 1, "NOT") && IsWord(tokens, i + 2, "EXISTS"))
        {
            i += 3;
        }

        // main.t / temp.t: the schema is not part of the stored text.
        if (i + 2 < tokens.Count && tokens[i + 1].Text == "." &&
            (tokens[i].Value.Equals("main", StringComparison.OrdinalIgnoreCase) ||
             tokens[i].Value.Equals("temp", StringComparison.OrdinalIgnoreCase)))
        {
            i += 2;
        }

        if (i >= tokens.Count)
        {
            return null;
        }

        var last = tokens[^1].Text == ";" && tokens.Count > 1 ? tokens[^2] : tokens[^1];
        var tail = createSql[tokens[i].Start..last.End];
        return $"CREATE {(unique ? "UNIQUE " : string.Empty)}{kind} {tail}";
    }

    /// <summary>
    /// The columns and keys a stored <c>CREATE TABLE</c> text declares. Null when the text is missing or is not a
    /// CREATE TABLE with a column list (<c>CREATE TABLE … AS SELECT</c> has none).
    /// </summary>
    /// <param name="createSql">The stored text.</param>
    /// <returns>The declaration, or <see langword="null"/>.</returns>
    internal static DeclaredTable? ParseTable(string? createSql)
    {
        if (string.IsNullOrWhiteSpace(createSql))
        {
            return null;
        }

        var tokens = Tokenize(createSql);
        int name = NameTokenIndex(tokens, TableKeyword);
        if (name < 0 || name + 1 >= tokens.Count || tokens[name + 1].Text != "(")
        {
            return null;
        }

        int open = name + 1;
        int close = MatchingParen(tokens, open);
        if (close < 0)
        {
            return null;
        }

        var table = new DeclaredTable(tokens[name].Value, tokens[name].Start, tokens[name].End, tokens[open].End, tokens[close].Start)
        {
            QualifiedNameStart = name >= 2 && tokens[name - 1].Text == "." ? tokens[name - 2].Start : tokens[name].Start,
        };
        foreach (var (start, end) in SplitTopLevel(tokens, open + 1, close))
        {
            if (start >= end)
            {
                continue;
            }

            if (tokens[start].Kind == TokenKind.Word && TableConstraintWords.Contains(tokens[start].Text))
            {
                ReadTableConstraint(tokens, start, end, table);
            }
            else
            {
                ReadColumn(createSql, tokens, start, end, table);
            }
        }

        return table;
    }

    /// <summary>
    /// The stored text after an <c>ALTER TABLE</c>, edited as SQLite edits it: <c>RENAME TO</c> writes the new name in
    /// double quotes, <c>RENAME COLUMN</c> renames the column and its uses in the table's constraints, <c>ADD COLUMN</c>
    /// writes the definition after the last column, and <c>DROP COLUMN</c> takes the definition out with its comma.
    /// <c>ADD [CONSTRAINT name] …</c> writes the table constraint after the last definition and <c>DROP CONSTRAINT name</c>
    /// takes the named table constraint out with its comma (issue #874). A schema-qualified table name
    /// (<c>sales.orders</c>) is read like a bare one. An ALTER this text cannot follow (<c>ALTER COLUMN</c>, or a
    /// <c>DROP CONSTRAINT</c> whose constraint the text does not declare) returns null, so the table reports the schema
    /// its columns describe rather than a stale text; a text with no column list is returned unchanged.
    /// </summary>
    /// <param name="createSql">The stored text before the statement.</param>
    /// <param name="alterSql">The ALTER TABLE statement.</param>
    /// <returns>The stored text after the statement.</returns>
    internal static string? ApplyAlter(string? createSql, string alterSql)
    {
        if (ParseTable(createSql) is not { } table)
        {
            return createSql;
        }

        var text = createSql!;
        var tokens = Tokenize(alterSql);

        // ALTER TABLE name …: the action starts after the (possibly schema-qualified) table name.
        int i = 2;
        if (!IsWord(tokens, 0, "ALTER") || !IsWord(tokens, 1, TableKeyword) || i >= tokens.Count)
        {
            return text;
        }

        i++;
        if (i + 1 < tokens.Count && tokens[i].Text == ".")
        {
            i += 2;
        }

        if (IsWord(tokens, i, "RENAME"))
        {
            return ApplyRename(text, table, tokens, alterSql, i);
        }

        if (IsWord(tokens, i, "ADD"))
        {
            return ApplyAdd(text, table, tokens, alterSql, i);
        }

        return IsWord(tokens, i, "DROP") ? ApplyDrop(text, table, tokens, i) : null;
    }

    /// <summary>
    /// The text an <c>ALTER TABLE</c> edits: the one read before the statement ran, unless the statement itself already
    /// edited the table's text — <c>DROP CONSTRAINT … CASCADE</c> takes the table's own referencing foreign keys out of it
    /// — in which case that newer text is the base.
    /// </summary>
    /// <param name="before">The text read before the statement ran.</param>
    /// <param name="current">The table's text after the statement ran.</param>
    /// <returns>The text to apply the statement to.</returns>
    internal static string? AlterBase(string? before, string? current) =>
        current is not null && !ReferenceEquals(current, before) ? current : before;

    /// <summary>The stored text after <c>RENAME TO</c> or <c>RENAME [COLUMN] … TO</c>.</summary>
    private static string ApplyRename(string text, DeclaredTable table, List<Token> tokens, string alterSql, int i)
    {
        if (IsWord(tokens, i + 1, "TO") && i + 2 < tokens.Count)
        {
            // The text names the table the engine registers: a qualified target replaces the whole stored name as it was
            // written; a bare one, written quoted as SQLite writes it, replaces only the last part, so the table stays
            // in its schema (QualifiedName.RenameTarget).
            return i + 4 < tokens.Count && tokens[i + 3].Text == "."
                ? text[..table.QualifiedNameStart] + alterSql[tokens[i + 2].Start..tokens[i + 4].End] + text[table.NameEnd..]
                : text[..table.NameStart] + Quote(tokens[i + 2].Value) + text[table.NameEnd..];
        }

        int at = IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
        if (at + 2 < tokens.Count && IsWord(tokens, at + 1, "TO"))
        {
            var target = tokens[at + 2];
            var spelled = target.Kind == TokenKind.Quoted ? Quote(target.Value) : target.Text;
            return RenameColumn(text, table, tokens[at].Value, spelled);
        }

        return text;
    }

    /// <summary>The stored text after <c>ADD [COLUMN] definition</c> or <c>ADD [CONSTRAINT name] constraint</c>.</summary>
    private static string? ApplyAdd(string text, DeclaredTable table, List<Token> tokens, string alterSql, int i)
    {
        int at = IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
        if (at >= tokens.Count || table.Columns.Count == 0)
        {
            return null;
        }

        var last = tokens[^1].Text == ";" && tokens.Count > at + 1 ? tokens[^2] : tokens[^1];
        var definition = alterSql[tokens[at].Start..last.End];

        // A table constraint goes after the last definition, a column after the last column.
        bool isConstraint = at == i + 1 && tokens[at].Kind == TokenKind.Word && TableConstraintWords.Contains(tokens[at].Text);
        int insertAt = isConstraint ? LastDefinitionEnd(table) : table.Columns[^1].End;
        return text[..insertAt] + ", " + definition + text[insertAt..];
    }

    /// <summary>The stored text after <c>DROP CONSTRAINT [IF EXISTS] name</c> or <c>DROP [COLUMN] [IF EXISTS] name</c>.</summary>
    private static string? ApplyDrop(string text, DeclaredTable table, List<Token> tokens, int i)
    {
        bool constraint = IsWord(tokens, i + 1, ConstraintKeyword);
        int at = constraint || IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
        bool ifExists = IsWord(tokens, at, "IF") && IsWord(tokens, at + 1, "EXISTS");
        if (ifExists)
        {
            at += 2;
        }

        if (at >= tokens.Count)
        {
            return constraint ? null : text;
        }

        return constraint
            ? DropConstraint(text, table, tokens[at].Value, ifExists)
            : DropColumn(text, table, tokens[at].Value);
    }

    /// <summary>The end of the last column or table-constraint definition of the body.</summary>
    private static int LastDefinitionEnd(DeclaredTable table)
    {
        int end = table.Columns.Count > 0 ? table.Columns[^1].End : table.BodyStart;
        foreach (var constraint in table.Constraints)
        {
            if (!constraint.IsColumnLevel && constraint.End > end)
            {
                end = constraint.End;
            }
        }

        return end;
    }

    /// <summary>
    /// Takes a table constraint out of the text with the separator before it: the one declared under
    /// <paramref name="name"/>, or — for the deterministic <c>CHECK:table:n</c> name an unnamed CHECK is reported
    /// under — the n-th table-level CHECK. Null when the text declares no such constraint (it is then stale), unless
    /// <c>IF EXISTS</c> made the statement a no-op.
    /// </summary>
    private static string? DropConstraint(string text, DeclaredTable table, string name, bool ifExists)
    {
        var target = table.Constraints.Find(c => !c.IsColumnLevel && name.Equals(c.Name, StringComparison.OrdinalIgnoreCase))
            ?? FindCheckByOrdinal(table, name)
            ?? FindUnnamedTableKey(table, name);
        if (target is null)
        {
            // A column's own key clause (`code TEXT UNIQUE`, `id INTEGER CONSTRAINT pk_t PRIMARY KEY`) is taken out of the
            // column definition, which stays.
            return DropColumnKeyClause(text, table, name) ?? (ifExists ? text : null);
        }

        // The dropped clause is cut from the end of the definition before it, so its leading comma goes with it.
        int previousEnd = table.Columns.Select(static column => column.End)
            .Concat(table.Constraints.Where(static constraint => !constraint.IsColumnLevel).Select(static constraint => constraint.End))
            .Where(end => end <= target.Start)
            .Append(table.BodyStart)
            .Max();

        return text[..previousEnd] + text[target.End..];
    }

    /// <summary>
    /// The unnamed table-level key a deterministic name stands for (<c>PRIMARY_KEY:t</c>, <c>UNIQUE:t:a,b</c>,
    /// <c>FOREIGN_KEY:t:a:p</c> — see <see cref="DeclaredConstraintNames.TryParseGenerated"/>), or null.
    /// </summary>
    private static DeclaredConstraint? FindUnnamedTableKey(DeclaredTable table, string name)
    {
        if (!DeclaredConstraintNames.TryParseGenerated(name, out var kind, out var columns))
        {
            // The PostgreSQL-style profiles report an unnamed PRIMARY KEY as <table>_pkey; accept that spelling
            // for a drop even though it does not follow the SQLite deterministic scheme.
            if (!DeclaredConstraintNames.IsDefaultPrimaryKeyName(name, table.Name))
            {
                return null;
            }

            kind = DeclaredConstraintKind.PrimaryKey;
            columns = [];
        }

        return table.Constraints.Find(c =>
            !c.IsColumnLevel && c.Name is null && c.Kind == kind && DeclaredConstraintNames.KeyMatches(kind, c.Columns, columns));
    }

    /// <summary>
    /// Takes a key clause out of a column definition: the column constraint declared under <paramref name="name"/>, or
    /// the unnamed <c>PRIMARY KEY</c>, <c>UNIQUE</c> or <c>REFERENCES</c> clause a deterministic name stands for. The
    /// clause runs from its keyword (or its <c>CONSTRAINT name</c> prefix) to the next column constraint. Null when the
    /// text declares no such clause.
    /// </summary>
    private static string? DropColumnKeyClause(string text, DeclaredTable table, string name)
    {
        DeclaredConstraintKind kind;
        string? column;
        var named = table.Constraints.Find(c => c.IsColumnLevel && name.Equals(c.Name, StringComparison.OrdinalIgnoreCase));
        if (named is not null)
        {
            kind = named.Kind;
            column = named.Columns.FirstOrDefault();
        }
        else if (DeclaredConstraintNames.TryParseGenerated(name, out kind, out var columns))
        {
            column = GeneratedKeyColumn(table, kind, columns);
        }
        else if (DeclaredConstraintNames.IsDefaultPrimaryKeyName(name, table.Name))
        {
            // The PostgreSQL-style profiles report an unnamed PRIMARY KEY as <table>_pkey; find its column-level
            // clause the same way the PRIMARY_KEY marker is found.
            kind = DeclaredConstraintKind.PrimaryKey;
            column = GeneratedKeyColumn(table, kind, []);
        }
        else
        {
            return null;
        }

        var declared = column is null ? null : table.Columns.Find(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase));
        if (declared is null)
        {
            return null;
        }

        var tokens = Tokenize(text);
        int first = tokens.FindIndex(t => t.Start >= declared.Start);
        int last = tokens.FindLastIndex(t => t.End <= declared.End);
        if (first < 0 || last < first)
        {
            return null;
        }

        int clauseStart = FindColumnKeyClause(tokens, first + 1, last + 1, kind, named?.Name);
        if (clauseStart < 0)
        {
            return null;
        }

        int clauseEnd = ColumnKeyClauseEnd(tokens, clauseStart, last + 1);
        return text[..tokens[clauseStart - 1].End] + text[tokens[clauseEnd - 1].End..];
    }

    /// <summary>The one column whose own clause a deterministic key name can stand for, or null.</summary>
    private static string? GeneratedKeyColumn(DeclaredTable table, DeclaredConstraintKind kind, List<string> columns)
    {
        if (kind == DeclaredConstraintKind.PrimaryKey)
        {
            return table.PrimaryKey.Count == 1 ? table.PrimaryKey[0] : null;
        }

        // A foreign key's deterministic name carries its first column only; a UNIQUE names all of them.
        return columns.Count == 1 || kind == DeclaredConstraintKind.ForeignKey ? columns.FirstOrDefault() : null;
    }

    /// <summary>The index of the token that starts the key clause in a column definition's tokens, or -1.</summary>
    private static int FindColumnKeyClause(List<Token> tokens, int start, int end, DeclaredConstraintKind kind, string? name)
    {
        var keyword = kind switch
        {
            DeclaredConstraintKind.PrimaryKey => PrimaryKeyword,
            DeclaredConstraintKind.Unique => UniqueKeyword,
            DeclaredConstraintKind.ForeignKey => ReferencesKeyword,
            _ => null,
        };

        int i = start;
        while (keyword is not null && i < end)
        {
            if (tokens[i].Text == "(")
            {
                i = MatchingParen(tokens, i) + 1;
                continue;
            }

            bool prefixed = IsWord(tokens, i, ConstraintKeyword) && i + 2 < end;
            if (name is not null && prefixed && tokens[i + 1].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }

            if (name is null && prefixed)
            {
                i += 3; // a named clause is not the unnamed one a deterministic name stands for
                continue;
            }

            if (name is null && IsWord(tokens, i, keyword))
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary>The index just past a column key clause: the next column constraint, or the end of the column.</summary>
    private static int ColumnKeyClauseEnd(List<Token> tokens, int clauseStart, int end)
    {
        int i = IsWord(tokens, clauseStart, ConstraintKeyword) ? clauseStart + 3 : clauseStart + 1;
        while (i < end)
        {
            if (tokens[i].Text == "(")
            {
                i = MatchingParen(tokens, i) + 1;
                continue;
            }

            if (StartsColumnConstraint(tokens, i))
            {
                return i;
            }

            i++;
        }

        return end;
    }

    /// <summary>
    /// Whether the token at <paramref name="i"/> starts another column constraint inside a key clause. AUTOINCREMENT
    /// belongs to a PRIMARY KEY, <c>SET NULL</c> / <c>SET DEFAULT</c> and <c>NOT DEFERRABLE</c> to a REFERENCES clause;
    /// <c>NOT NULL</c> starts the next constraint.
    /// </summary>
    private static bool StartsColumnConstraint(List<Token> tokens, int i)
    {
        if (tokens[i].Kind != TokenKind.Word || !ColumnConstraintWords.Contains(tokens[i].Text) ||
            IsWord(tokens, i, "AUTOINCREMENT") || IsWord(tokens, i - 1, "SET"))
        {
            return false;
        }

        return !IsWord(tokens, i, "NOT") || IsWord(tokens, i + 1, "NULL");
    }

    private static DeclaredConstraint? FindCheckByOrdinal(DeclaredTable table, string name)
    {
        // TableConstraints reports an unnamed table CHECK as CHECK:<table>:<n> (1-based, counting every table CHECK).
        int separator = name.LastIndexOf(':');
        if (!name.StartsWith("CHECK:", StringComparison.OrdinalIgnoreCase) || separator < 0 ||
            !int.TryParse(name.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) ||
            ordinal < 1)
        {
            return null;
        }

        int seen = 0;
        foreach (var constraint in table.Constraints)
        {
            if (!constraint.IsColumnLevel && constraint.Kind == DeclaredConstraintKind.Check && ++seen == ordinal)
            {
                return constraint;
            }
        }

        return null;
    }

    /// <summary>
    /// The table an <c>ALTER TABLE</c> names, and the name it has afterwards (the new name of <c>RENAME TO</c>, else the
    /// same name). Null when the text is not an ALTER TABLE.
    /// </summary>
    /// <param name="alterSql">The ALTER TABLE statement.</param>
    /// <returns>The table's name before and after the statement, or <see langword="null"/>.</returns>
    internal static (string Before, string After)? AlteredTableNames(string alterSql)
    {
        var tokens = Tokenize(alterSql);
        if (!IsWord(tokens, 0, "ALTER") || !IsWord(tokens, 1, TableKeyword) || tokens.Count < 3)
        {
            return null;
        }

        // A schema-qualified name (`sales.orders`) is the table's whole name: the engine registers it under that flat
        // key, so reading only the last part missed the table and left its stored text stale (issue #874).
        var (before, i) = ReadQualifiedName(tokens, 2);
        if (IsWord(tokens, i + 1, "RENAME") && IsWord(tokens, i + 2, "TO") && i + 3 < tokens.Count)
        {
            return (before, DataStructures.QualifiedName.RenameTarget(before, ReadQualifiedName(tokens, i + 3).Name));
        }

        return (before, before);
    }

    /// <summary>Reads <c>name</c> or <c>schema.name</c> at <paramref name="at"/>; returns it and its last token's index.</summary>
    private static (string Name, int Last) ReadQualifiedName(List<Token> tokens, int at) =>
        at + 2 < tokens.Count && tokens[at + 1].Text == "." && tokens[at + 2].Kind != TokenKind.Symbol
            ? (tokens[at].Value + "." + tokens[at + 2].Value, at + 2)
            : (tokens[at].Value, at);

    /// <summary>A name written as SQLite writes a renamed object: in double quotes, an inner quote doubled.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The quoted name.</returns>
    internal static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// Whether a declared type makes an <c>INTEGER PRIMARY KEY</c> column the table's rowid (exactly <c>INTEGER</c>, in
    /// any case), which SQLite gives no automatic index.
    /// </summary>
    /// <param name="declaredType">The declared type text.</param>
    /// <returns><see langword="true"/> for <c>INTEGER</c>.</returns>
    internal static bool IsRowIdType(string? declaredType) =>
        string.Equals(declaredType?.Trim(), "INTEGER", StringComparison.OrdinalIgnoreCase);

    private static string RenameColumn(string text, DeclaredTable table, string oldName, string newSpelling)
    {
        // The column's name token, and its uses in CHECK, DEFAULT and GENERATED expressions and in the key lists of
        // table constraints, edited in text order.
        var tokens = Tokenize(text);
        var edits = table.Columns
            .Where(c => c.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase))
            .Select(static c => (c.NameStart, c.NameEnd))
            .ToList();
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (table.ExpressionSpans.Exists(span => token.Start >= span.Start && token.End <= span.End) &&
                IsColumnUse(tokens, i, oldName))
            {
                edits.Add((token.Start, token.End));
            }
        }

        edits.Sort();
        var builder = new StringBuilder(text.Length + 8);
        int copied = 0;
        foreach (var (start, end) in edits.Distinct())
        {
            builder.Append(text, copied, start - copied).Append(newSpelling);
            copied = end;
        }

        return builder.Append(text, copied, text.Length - copied).ToString();
    }

    private static string DropColumn(string text, DeclaredTable table, string name)
    {
        int index = table.Columns.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return text;
        }

        var column = table.Columns[index];
        if (index > 0)
        {
            // From the end of the column before it: ", b TEXT" goes, and so does ",b TEXT".
            return text[..table.Columns[index - 1].End] + text[column.End..];
        }

        // The first column: it and the separator after it, up to the next definition.
        int next = index + 1 < table.Columns.Count
            ? table.Columns[index + 1].Start
            : table.FirstConstraintStart ?? column.End;
        return text[..column.Start] + text[next..];
    }

    private static void ReadColumn(string sql, List<Token> tokens, int start, int end, DeclaredTable table)
    {
        var nameToken = tokens[start];
        int i = start + 1;
        int typeStart = i;
        while (i < end && !(tokens[i].Kind == TokenKind.Word && ColumnConstraintWords.Contains(tokens[i].Text)))
        {
            i = tokens[i].Text == "(" ? MatchingParen(tokens, i) + 1 : i + 1;
        }

        var type = i > typeStart ? NormalizeType(sql, tokens, typeStart, i) : string.Empty;
        bool notNull = false;
        bool primaryKey = false;
        bool unique = false;
        string? defaultText = null;
        while (i < end)
        {
            var word = tokens[i].Kind == TokenKind.Word ? tokens[i].Text : null;
            if (word is null)
            {
                i++;
                continue;
            }

            if (word.Equals("NOT", StringComparison.OrdinalIgnoreCase) && IsWord(tokens, i + 1, "NULL"))
            {
                notNull = true;
                i += 2;
            }
            else if (word.Equals(PrimaryKeyword, StringComparison.OrdinalIgnoreCase))
            {
                primaryKey = true;
                i++;
            }
            else if (word.Equals(UniqueKeyword, StringComparison.OrdinalIgnoreCase))
            {
                unique = true;
                i++;
            }
            else if (word.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) && i + 1 < end)
            {
                (defaultText, i) = ReadDefault(sql, tokens, i + 1, end, table);
            }
            else if ((word.Equals(CheckKeyword, StringComparison.OrdinalIgnoreCase) || word.Equals("AS", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < end && tokens[i + 1].Text == "(")
            {
                int close = MatchingParen(tokens, i + 1);
                table.ExpressionSpans.Add((tokens[i + 1].End, tokens[close].Start));
                i = close + 1;
            }
            else if (word.Equals(ReferencesKeyword, StringComparison.OrdinalIgnoreCase))
            {
                i = ReadReference(tokens, i, end, [nameToken.Value], table);
            }
            else
            {
                i++;
            }
        }

        table.Columns.Add(new DeclaredColumn(
            nameToken.Value, type, notNull, defaultText, tokens[start].Start, tokens[end - 1].End, nameToken.Start, nameToken.End));
        if (primaryKey)
        {
            table.PrimaryKey.Clear();
            table.PrimaryKey.Add(nameToken.Value);
            table.AutoIndexes.Add((AutoIndexOrigin.PrimaryKey, [nameToken.Value]));
        }

        if (unique)
        {
            table.AutoIndexes.Add((AutoIndexOrigin.Unique, [nameToken.Value]));
        }

        ReadNamedColumnConstraints(tokens, start, end, nameToken.Value, table);
    }

    /// <summary>
    /// Records the <c>CONSTRAINT name</c> prefixes of a column's own constraints (<c>id INTEGER CONSTRAINT pk_t
    /// PRIMARY KEY</c>, <c>code TEXT CONSTRAINT uq_code UNIQUE</c>, <c>parent INTEGER CONSTRAINT fk_p REFERENCES p</c>),
    /// so a declared name is kept whichever of the two places declares it.
    /// </summary>
    private static void ReadNamedColumnConstraints(List<Token> tokens, int start, int end, string column, DeclaredTable table)
    {
        int i = start + 1;
        while (i + 2 < end)
        {
            if (tokens[i].Text == "(")
            {
                int close = MatchingParen(tokens, i);
                if (close < 0)
                {
                    return;
                }

                i = close + 1;
                continue;
            }

            var kind = IsWord(tokens, i, ConstraintKeyword) ? ReadConstraintKind(tokens, i + 2) : null;
            if (kind is { } declaredKind)
            {
                table.Constraints.Add(new DeclaredConstraint(
                    tokens[i + 1].Value, declaredKind, [column], tokens[i].Start, tokens[end - 1].End, IsColumnLevel: true));
                i += 2;
            }

            i++;
        }
    }

    /// <summary>
    /// The kind of constraint whose keyword starts at <paramref name="at"/> (<c>REFERENCES</c> being a column's foreign
    /// key), or null.
    /// </summary>
    private static DeclaredConstraintKind? ReadConstraintKind(List<Token> tokens, int at)
    {
        if (IsWord(tokens, at, PrimaryKeyword))
        {
            return DeclaredConstraintKind.PrimaryKey;
        }

        if (IsWord(tokens, at, UniqueKeyword))
        {
            return DeclaredConstraintKind.Unique;
        }

        if (IsWord(tokens, at, "FOREIGN") || IsWord(tokens, at, ReferencesKeyword))
        {
            return DeclaredConstraintKind.ForeignKey;
        }

        return IsWord(tokens, at, CheckKeyword) ? DeclaredConstraintKind.Check : null;
    }

    private static (string Text, int Next) ReadDefault(string sql, List<Token> tokens, int at, int end, DeclaredTable table)
    {
        if (tokens[at].Text == "(")
        {
            int close = MatchingParen(tokens, at);
            table.ExpressionSpans.Add((tokens[at].End, tokens[close].Start));
            return (sql[tokens[at].End..tokens[close].Start].Trim(), close + 1);
        }

        // A signed number is one default: DEFAULT -5, DEFAULT +4.
        if (tokens[at].Text is "-" or "+" && at + 1 < end)
        {
            return (sql[tokens[at].Start..tokens[at + 1].End], at + 2);
        }

        return (tokens[at].Text, at + 1);
    }

    private static void ReadTableConstraint(List<Token> tokens, int start, int end, DeclaredTable table)
    {
        table.FirstConstraintStart ??= tokens[start].Start;
        int i = start;
        string? constraintName = null;
        if (IsWord(tokens, i, ConstraintKeyword))
        {
            constraintName = i + 1 < end ? tokens[i + 1].Value : null;
            i += 2;
        }

        if (IsWord(tokens, i, CheckKeyword) && i + 1 < end && tokens[i + 1].Text == "(")
        {
            table.ExpressionSpans.Add((tokens[i + 1].End, tokens[MatchingParen(tokens, i + 1)].Start));
            table.Constraints.Add(new DeclaredConstraint(
                constraintName, DeclaredConstraintKind.Check, [], tokens[start].Start, tokens[end - 1].End, IsColumnLevel: false));
            return;
        }

        var kind = ReadConstraintKind(tokens, i);
        while (i < end && tokens[i].Text != "(")
        {
            i++;
        }

        if (i >= end)
        {
            return;
        }

        int close = MatchingParen(tokens, i);
        table.ExpressionSpans.Add((tokens[i].End, tokens[close].Start));
        var names = KeyColumnNames(tokens, i + 1, close);
        if (kind is { } declaredKind)
        {
            table.Constraints.Add(new DeclaredConstraint(
                constraintName, declaredKind, names, tokens[start].Start, tokens[end - 1].End, IsColumnLevel: false));
        }

        RecordTableKey(tokens, kind, names, close, end, table);
    }

    /// <summary>
    /// Records what a table-level key implies: a PRIMARY KEY replaces the key and gets an automatic index, a UNIQUE gets
    /// an automatic index, and a FOREIGN KEY reads its <c>REFERENCES</c> clause.
    /// </summary>
    private static void RecordTableKey(
        List<Token> tokens, DeclaredConstraintKind? kind, List<string> names, int close, int end, DeclaredTable table)
    {
        switch (kind)
        {
            case DeclaredConstraintKind.PrimaryKey:
                table.PrimaryKey.Clear();
                table.PrimaryKey.AddRange(names);
                table.AutoIndexes.Add((AutoIndexOrigin.PrimaryKey, names));
                break;
            case DeclaredConstraintKind.Unique:
                table.AutoIndexes.Add((AutoIndexOrigin.Unique, names));
                break;
            case DeclaredConstraintKind.ForeignKey:
                int references = close + 1;
                while (references < end && !IsWord(tokens, references, ReferencesKeyword))
                {
                    references++;
                }

                if (references < end)
                {
                    ReadReference(tokens, references, end, names, table);
                }

                break;
        }
    }

    /// <summary>Reads <c>REFERENCES parent [(cols)] [ON DELETE …] [ON UPDATE …]</c>; returns the index after it.</summary>
    private static int ReadReference(List<Token> tokens, int at, int end, List<string> from, DeclaredTable table)
    {
        int i = at + 1;
        if (i >= end)
        {
            return i;
        }

        var parent = tokens[i].Value;
        i++;
        List<string> to = [];
        if (i < end && tokens[i].Text == "(")
        {
            int close = MatchingParen(tokens, i);
            to = KeyColumnNames(tokens, i + 1, close);
            i = close + 1;
        }

        string onDelete = "NO ACTION";
        string onUpdate = "NO ACTION";
        while (i < end && IsWord(tokens, i, "ON") && i + 2 < end)
        {
            bool delete = IsWord(tokens, i + 1, "DELETE");
            int actionStart = i + 2;
            int actionEnd = actionStart + 1;
            if (IsWord(tokens, actionStart, "SET") || IsWord(tokens, actionStart, "NO"))
            {
                actionEnd++;
            }

            var action = string.Join(' ', tokens.Skip(actionStart).Take(actionEnd - actionStart).Select(static t => t.Text.ToUpperInvariant()));
            if (delete)
            {
                onDelete = action;
            }
            else
            {
                onUpdate = action;
            }

            i = actionEnd;
        }

        table.ForeignKeys.Add(new DeclaredForeignKey(parent, from, to, onUpdate, onDelete));
        return i;
    }

    private static List<string> KeyColumnNames(List<Token> tokens, int start, int end)
    {
        var names = new List<string>();
        foreach (var (s, e) in SplitTopLevel(tokens, start, end))
        {
            if (s < e)
            {
                names.Add(tokens[s].Value);
            }
        }

        return names;
    }

    /// <summary>
    /// The declared type as SQLite reports it: its words joined by one space, a parenthesised size kept as written
    /// (<c>VARCHAR(20)</c>, <c>DECIMAL(10, 2)</c>).
    /// </summary>
    private static string NormalizeType(string sql, List<Token> tokens, int start, int end)
    {
        var builder = new StringBuilder();
        int i = start;
        while (i < end)
        {
            if (tokens[i].Text == "(")
            {
                int close = MatchingParen(tokens, i);
                builder.Append(sql, tokens[i].Start, tokens[close].End - tokens[i].Start);
                i = close + 1;
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(tokens[i].Text);
            i++;
        }

        return builder.ToString();
    }

    private static bool IsColumnUse(List<Token> tokens, int i, string name) =>
        tokens[i].Kind is TokenKind.Word or TokenKind.Quoted &&
        tokens[i].Value.Equals(name, StringComparison.OrdinalIgnoreCase) &&
        (i == 0 || tokens[i - 1].Text != ".") &&
        (i + 1 >= tokens.Count || tokens[i + 1].Text != "(");

    /// <summary>The index of the object name token after <c>CREATE … KIND [IF NOT EXISTS] [schema.]</c>, or -1.</summary>
    private static int NameTokenIndex(List<Token> tokens, string kind)
    {
        int i = 0;
        while (i < tokens.Count && !IsWord(tokens, i, kind))
        {
            if (tokens[i].Kind != TokenKind.Word)
            {
                return -1;
            }

            i++;
        }

        i++;
        if (IsWord(tokens, i, "IF") && IsWord(tokens, i + 1, "NOT") && IsWord(tokens, i + 2, "EXISTS"))
        {
            i += 3;
        }

        if (i + 2 < tokens.Count && tokens[i + 1].Text == ".")
        {
            i += 2;
        }

        return i < tokens.Count ? i : -1;
    }

    private static IEnumerable<(int Start, int End)> SplitTopLevel(List<Token> tokens, int start, int end)
    {
        int itemStart = start;
        int i = start;
        while (i < end)
        {
            if (tokens[i].Text == "(")
            {
                i = MatchingParen(tokens, i);
                if (i < 0)
                {
                    yield break;
                }
            }
            else if (tokens[i].Text == ",")
            {
                yield return (itemStart, i);
                itemStart = i + 1;
            }

            i++;
        }

        yield return (itemStart, end);
    }

    private static int MatchingParen(List<Token> tokens, int open)
    {
        int depth = 0;
        for (int i = open; i < tokens.Count; i++)
        {
            if (tokens[i].Text == "(")
            {
                depth++;
            }
            else if (tokens[i].Text == ")" && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsWord(List<Token> tokens, int i, string word) =>
        i >= 0 && i < tokens.Count && tokens[i].Kind == TokenKind.Word &&
        tokens[i].Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>Splits SQL into words, quoted names, string literals, numbers and punctuation; comments are skipped.</summary>
    private static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + 2;
            }
            else if (c is '"' or '`' or '[' or '\'')
            {
                char closeChar = c == '[' ? ']' : c;
                int j = i + 1;
                var value = new StringBuilder();
                while (j < sql.Length)
                {
                    if (sql[j] == closeChar)
                    {
                        if (closeChar != ']' && j + 1 < sql.Length && sql[j + 1] == closeChar)
                        {
                            value.Append(closeChar);
                            j += 2;
                            continue;
                        }

                        break;
                    }

                    value.Append(sql[j]);
                    j++;
                }

                int end = Math.Min(j + 1, sql.Length);
                tokens.Add(new Token(c == '\'' ? TokenKind.String : TokenKind.Quoted, sql[i..end], value.ToString(), i, end));
                i = end;
            }
            else if (char.IsLetter(c) || c == '_' || ((c is 'x' or 'X') && i + 1 < sql.Length && sql[i + 1] == '\''))
            {
                int j = i + 1;
                if ((c is 'x' or 'X') && j < sql.Length && sql[j] == '\'')
                {
                    int close = sql.IndexOf('\'', j + 1);
                    j = close < 0 ? sql.Length : close + 1;
                    tokens.Add(new Token(TokenKind.String, sql[i..j], sql[i..j], i, j));
                    i = j;
                    continue;
                }

                while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] is '_' or '$'))
                {
                    j++;
                }

                tokens.Add(new Token(TokenKind.Word, sql[i..j], sql[i..j], i, j));
                i = j;
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < sql.Length && char.IsDigit(sql[i + 1])))
            {
                int j = i + 1;
                while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '.' ||
                    (sql[j] is '+' or '-' && sql[j - 1] is 'e' or 'E')))
                {
                    j++;
                }

                tokens.Add(new Token(TokenKind.Number, sql[i..j], sql[i..j], i, j));
                i = j;
            }
            else
            {
                tokens.Add(new Token(TokenKind.Symbol, sql[i..(i + 1)], sql[i..(i + 1)], i, i + 1));
                i++;
            }
        }

        return tokens;
    }

    private enum TokenKind
    {
        Word,
        Quoted,
        String,
        Number,
        Symbol,
    }

    /// <summary>A token: its text as written, its value (a quoted name or string without its quotes) and its span.</summary>
    private readonly record struct Token(TokenKind Kind, string Text, string Value, int Start, int End);
}

/// <summary>Where an automatic index of SQLite's comes from: a PRIMARY KEY or a UNIQUE constraint.</summary>
internal enum AutoIndexOrigin
{
    /// <summary>A PRIMARY KEY that is not the rowid (<c>origin = 'pk'</c>).</summary>
    PrimaryKey,

    /// <summary>A UNIQUE constraint (<c>origin = 'u'</c>).</summary>
    Unique,
}

/// <summary>A column as its CREATE TABLE text declares it, with its span in that text.</summary>
/// <param name="Name">The column name.</param>
/// <param name="Type">The declared type, as SQLite reports it (empty when none is declared).</param>
/// <param name="NotNull">Whether the column declares NOT NULL.</param>
/// <param name="DefaultText">The DEFAULT as written (a parenthesised expression without its parentheses), or null.</param>
/// <param name="Start">The start of the definition.</param>
/// <param name="End">The end of the definition.</param>
/// <param name="NameStart">The start of the name token.</param>
/// <param name="NameEnd">The end of the name token.</param>
internal sealed record DeclaredColumn(string Name, string Type, bool NotNull, string? DefaultText, int Start, int End, int NameStart, int NameEnd);

/// <summary>A foreign key as the CREATE TABLE text declares it.</summary>
/// <param name="Parent">The referenced table.</param>
/// <param name="From">The child columns.</param>
/// <param name="To">The parent columns (empty when the reference names none).</param>
/// <param name="OnUpdate">The ON UPDATE action.</param>
/// <param name="OnDelete">The ON DELETE action.</param>
internal sealed record DeclaredForeignKey(string Parent, List<string> From, List<string> To, string OnUpdate, string OnDelete);

/// <summary>A CREATE TABLE text read: its name, columns, keys and the spans ALTER TABLE edits.</summary>
internal sealed class DeclaredTable(string name, int nameStart, int nameEnd, int bodyStart, int bodyEnd)
{
    /// <summary>Gets the table name.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the start of the name token.</summary>
    public int NameStart { get; } = nameStart;

    /// <summary>Gets the end of the name token.</summary>
    public int NameEnd { get; } = nameEnd;

    /// <summary>Gets the position after the column list's opening parenthesis.</summary>
    public int BodyStart { get; } = bodyStart;

    /// <summary>Gets the position of the column list's closing parenthesis.</summary>
    public int BodyEnd { get; } = bodyEnd;

    /// <summary>Gets the columns, in declaration order.</summary>
    public List<DeclaredColumn> Columns { get; } = [];

    /// <summary>Gets the primary key's columns, in key order (empty when none is declared).</summary>
    public List<string> PrimaryKey { get; } = [];

    /// <summary>Gets the keys SQLite gives an automatic index, in the order it numbers them.</summary>
    public List<(AutoIndexOrigin Origin, List<string> Columns)> AutoIndexes { get; } = [];

    /// <summary>Gets the foreign keys, in declaration order.</summary>
    public List<DeclaredForeignKey> ForeignKeys { get; } = [];

    /// <summary>Gets the spans of CHECK, DEFAULT and GENERATED expressions and of table-constraint key lists.</summary>
    public List<(int Start, int End)> ExpressionSpans { get; } = [];

    /// <summary>Gets or sets the start of the first table constraint, when there is one.</summary>
    public int? FirstConstraintStart { get; set; }

    /// <summary>Gets the start of the whole name, its schema qualifier included (<c>sales.orders</c>).</summary>
    public int QualifiedNameStart { get; init; }

    /// <summary>
    /// Gets the constraints the text declares — every table constraint, and each column constraint written with a
    /// <c>CONSTRAINT name</c> prefix — in declaration order.
    /// </summary>
    public List<DeclaredConstraint> Constraints { get; } = [];
}

/// <summary>The kind of a constraint a CREATE TABLE text declares.</summary>
internal enum DeclaredConstraintKind
{
    /// <summary>PRIMARY KEY.</summary>
    PrimaryKey,

    /// <summary>UNIQUE.</summary>
    Unique,

    /// <summary>FOREIGN KEY, or a column's REFERENCES.</summary>
    ForeignKey,

    /// <summary>CHECK.</summary>
    Check,
}

/// <summary>A constraint as the CREATE TABLE text declares it, with its span in that text.</summary>
/// <param name="Name">The declared name (<c>CONSTRAINT name</c>), or null for an unnamed constraint.</param>
/// <param name="Kind">The constraint kind.</param>
/// <param name="Columns">The key columns (the column itself for a column constraint; empty for a CHECK).</param>
/// <param name="Start">The start of the definition (or of the <c>CONSTRAINT</c> word, for a column constraint).</param>
/// <param name="End">The end of the definition.</param>
/// <param name="IsColumnLevel">Whether the constraint is part of a column definition.</param>
internal sealed record DeclaredConstraint(
    string? Name, DeclaredConstraintKind Kind, List<string> Columns, int Start, int End, bool IsColumnLevel);
