// <copyright file="SqliteSchemaText.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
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
    /// <summary>The words that end a column's declared type: the first word of a column constraint.</summary>
    private static readonly FrozenSet<string> ColumnConstraintWords = new[]
    {
        "CONSTRAINT", "PRIMARY", "NOT", "NULL", "UNIQUE", "CHECK", "DEFAULT", "COLLATE", "REFERENCES", "GENERATED",
        "AS", "AUTOINCREMENT", "IDENTITY", "LOCALE",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The words that start a table constraint in a CREATE TABLE body.</summary>
    private static readonly FrozenSet<string> TableConstraintWords = new[]
    {
        "CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "FOREIGN",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kinds of object whose statement SQLite stores.</summary>
    private static readonly FrozenSet<string> ObjectKinds = new[]
    {
        "TABLE", "INDEX", "VIEW", "TRIGGER",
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

        bool unique = IsWord(tokens, i, "UNIQUE");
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
        int name = NameTokenIndex(tokens, "TABLE");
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

        var table = new DeclaredTable(tokens[name].Value, tokens[name].Start, tokens[name].End, tokens[open].End, tokens[close].Start);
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
    /// An ALTER this text cannot follow (<c>ALTER COLUMN</c>, <c>ADD CONSTRAINT</c>, <c>DROP CONSTRAINT</c>) returns null,
    /// so the table reports the schema its columns describe rather than a stale text; a text with no column list is
    /// returned unchanged.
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
        if (!IsWord(tokens, 0, "ALTER") || !IsWord(tokens, 1, "TABLE") || i >= tokens.Count)
        {
            return text;
        }

        i++;
        if (i + 1 < tokens.Count && tokens[i].Text == ".")
        {
            i += 2;
        }

        if (IsWord(tokens, i, "RENAME") && IsWord(tokens, i + 1, "TO") && i + 2 < tokens.Count)
        {
            return text[..table.NameStart] + Quote(tokens[i + 2].Value) + text[table.NameEnd..];
        }

        if (IsWord(tokens, i, "RENAME"))
        {
            int at = IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
            if (at + 2 < tokens.Count && IsWord(tokens, at + 1, "TO"))
            {
                var target = tokens[at + 2];
                var spelled = target.Kind == TokenKind.Quoted ? Quote(target.Value) : target.Text;
                return RenameColumn(text, table, tokens[at].Value, spelled);
            }

            return text;
        }

        if (IsWord(tokens, i, "ADD"))
        {
            int at = IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
            if (at >= tokens.Count || table.Columns.Count == 0 ||
                (at == i + 1 && tokens[at].Kind == TokenKind.Word && TableConstraintWords.Contains(tokens[at].Text)))
            {
                return null;
            }

            var last = tokens[^1].Text == ";" && tokens.Count > at + 1 ? tokens[^2] : tokens[^1];
            var definition = alterSql[tokens[at].Start..last.End];
            int insertAt = table.Columns[^1].End;
            return text[..insertAt] + ", " + definition + text[insertAt..];
        }

        if (IsWord(tokens, i, "DROP") && !IsWord(tokens, i + 1, "CONSTRAINT"))
        {
            int at = IsWord(tokens, i + 1, "COLUMN") ? i + 2 : i + 1;
            if (IsWord(tokens, at, "IF") && IsWord(tokens, at + 1, "EXISTS"))
            {
                at += 2;
            }

            return at < tokens.Count ? DropColumn(text, table, tokens[at].Value) : text;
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
        if (!IsWord(tokens, 0, "ALTER") || !IsWord(tokens, 1, "TABLE") || tokens.Count < 3)
        {
            return null;
        }

        int i = 2;
        if (i + 2 < tokens.Count && tokens[i + 1].Text == ".")
        {
            i += 2;
        }

        var before = tokens[i].Value;
        return IsWord(tokens, i + 1, "RENAME") && IsWord(tokens, i + 2, "TO") && i + 3 < tokens.Count
            ? (before, tokens[i + 3].Value)
            : (before, before);
    }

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
            else if (word.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
            {
                primaryKey = true;
                i++;
            }
            else if (word.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                unique = true;
                i++;
            }
            else if (word.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) && i + 1 < end)
            {
                (defaultText, i) = ReadDefault(sql, tokens, i + 1, end, table);
            }
            else if ((word.Equals("CHECK", StringComparison.OrdinalIgnoreCase) || word.Equals("AS", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < end && tokens[i + 1].Text == "(")
            {
                int close = MatchingParen(tokens, i + 1);
                table.ExpressionSpans.Add((tokens[i + 1].End, tokens[close].Start));
                i = close + 1;
            }
            else if (word.Equals("REFERENCES", StringComparison.OrdinalIgnoreCase))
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
        if (IsWord(tokens, i, "CONSTRAINT"))
        {
            i += 2;
        }

        if (IsWord(tokens, i, "CHECK") && i + 1 < end && tokens[i + 1].Text == "(")
        {
            table.ExpressionSpans.Add((tokens[i + 1].End, tokens[MatchingParen(tokens, i + 1)].Start));
            return;
        }

        bool primary = IsWord(tokens, i, "PRIMARY");
        bool unique = IsWord(tokens, i, "UNIQUE");
        bool foreign = IsWord(tokens, i, "FOREIGN");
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
        if (primary)
        {
            table.PrimaryKey.Clear();
            table.PrimaryKey.AddRange(names);
            table.AutoIndexes.Add((AutoIndexOrigin.PrimaryKey, names));
        }
        else if (unique)
        {
            table.AutoIndexes.Add((AutoIndexOrigin.Unique, names));
        }
        else if (foreign)
        {
            int references = close + 1;
            while (references < end && !IsWord(tokens, references, "REFERENCES"))
            {
                references++;
            }

            if (references < end)
            {
                ReadReference(tokens, references, end, names, table);
            }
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
        for (int i = start; i < end; i++)
        {
            if (tokens[i].Text == "(")
            {
                int close = MatchingParen(tokens, i);
                builder.Append(sql, tokens[i].Start, tokens[close].End - tokens[i].Start);
                i = close;
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(tokens[i].Text);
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
        for (int i = start; i < end; i++)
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
}
