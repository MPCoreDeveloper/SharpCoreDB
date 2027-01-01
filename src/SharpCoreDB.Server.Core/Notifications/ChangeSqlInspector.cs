// <copyright file="ChangeSqlInspector.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Notifications;

using SharpCoreDB.Server.Core.Transactions;

internal enum ChangeStatementKind
{
    None,
    Insert,
    Update,
    Delete,
    Truncate,
    Ddl,
}

internal sealed record ParsedChangeStatement(
    ChangeStatementKind Kind,
    string Table,
    string? Where,
    ParsedInsert? Insert,
    IReadOnlyList<string>? ChangedColumns);

/// <summary>
/// Lightweight SQL shape inspection for change capture and query dependency extraction. Runs only when the optional
/// notification service is enabled; it never changes SQL execution.
/// </summary>
internal static class ChangeSqlInspector
{
    public static ParsedChangeStatement Parse(string sql, Dictionary<string, object?>? parameters)
    {
        var text = (sql ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new ParsedChangeStatement(ChangeStatementKind.None, string.Empty, null, null, null);
        }

        var tokens = PgWireSql.Significant(text);
        if (tokens.Count == 0)
        {
            return new ParsedChangeStatement(ChangeStatementKind.None, string.Empty, null, null, null);
        }

        var first = tokens[0].Is(text, "WITH")
            ? FindWriteWord(tokens, text)
            : tokens[0].Text(text).ToUpperInvariant();

        if (first == "INSERT")
        {
            if (StatementInspector.TryParseSingleRowInsert(text, parameters ?? new Dictionary<string, object?>(), out var insert))
            {
                return new ParsedChangeStatement(ChangeStatementKind.Insert, insert.Table, null, insert, null);
            }

            var table = FindTableAfter(text, tokens, "INTO");
            return new ParsedChangeStatement(ChangeStatementKind.Insert, table, null, null, null);
        }

        if (first == "UPDATE")
        {
            var updateIndex = IndexOfWord(tokens, text, "UPDATE");
            var table = ReadIdentifier(text, tokens, updateIndex + 1, out var afterTable);
            var setIndex = IndexOfWord(tokens, text, "SET", afterTable);
            var whereIndex = FindTopLevelWord(tokens, text, "WHERE", setIndex >= 0 ? setIndex + 1 : afterTable);
            var columns = setIndex >= 0 ? ReadSetColumns(text, tokens, setIndex + 1, whereIndex) : null;
            var where = whereIndex >= 0 ? ExtractClause(text, tokens[whereIndex].Start) : null;
            return new ParsedChangeStatement(ChangeStatementKind.Update, table, where, null, columns);
        }

        if (first == "DELETE")
        {
            var deleteIndex = IndexOfWord(tokens, text, "DELETE");
            var fromIndex = IndexOfWord(tokens, text, "FROM", deleteIndex + 1);
            var tableIndex = fromIndex >= 0 ? fromIndex + 1 : deleteIndex + 1;
            var table = ReadIdentifier(text, tokens, tableIndex, out var afterTable);
            var whereIndex = FindTopLevelWord(tokens, text, "WHERE", afterTable);
            var where = whereIndex >= 0 ? ExtractClause(text, tokens[whereIndex].Start) : null;
            return new ParsedChangeStatement(ChangeStatementKind.Delete, table, where, null, null);
        }

        if (first == "TRUNCATE")
        {
            var truncateIndex = IndexOfWord(tokens, text, "TRUNCATE");
            var tableIndex = truncateIndex + 1;
            if (tableIndex < tokens.Count && tokens[tableIndex].Is(text, "TABLE"))
            {
                tableIndex++;
            }

            var table = ReadIdentifier(text, tokens, tableIndex, out _);
            return new ParsedChangeStatement(ChangeStatementKind.Truncate, table, null, null, null);
        }

        if (first is "DROP" or "ALTER" or "CREATE")
        {
            var tableIndex = IndexOfWord(tokens, text, "TABLE");
            if (tableIndex >= 0 && tableIndex + 1 < tokens.Count)
            {
                if (tokens[tableIndex + 1].Is(text, "IF"))
                {
                    tableIndex += 3; // IF [NOT] EXISTS
                }
                else
                {
                    tableIndex++;
                }

                var table = ReadIdentifier(text, tokens, tableIndex, out _);
                if (table.Length > 0)
                {
                    return new ParsedChangeStatement(ChangeStatementKind.Ddl, table, null, null, null);
                }
            }
        }

        return new ParsedChangeStatement(ChangeStatementKind.None, string.Empty, null, null, null);
    }

    public static IReadOnlyCollection<string> ExtractTables(string query)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return tables;
        }

        var tokens = PgWireSql.Significant(query);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Is(query, "FROM") || tokens[i].Is(query, "JOIN"))
            {
                var table = TryReadIdentifier(query, tokens, i + 1, out var after);
                if (table.Length > 0)
                {
                    tables.Add(table);
                }

                // Comma-separated tables after FROM: FROM a, b
                if (tokens[i].Is(query, "FROM"))
                {
                    var cursor = after;
                    while (cursor < tokens.Count)
                    {
                        if (tokens[cursor].Is(query, "WHERE") || tokens[cursor].Is(query, "ORDER") ||
                            tokens[cursor].Is(query, "GROUP") || tokens[cursor].Is(query, "LIMIT") ||
                            tokens[cursor].Is(query, "HAVING") || tokens[cursor].Is(query, "UNION"))
                        {
                            break;
                        }

                        if (tokens[cursor].Text(query) == ",")
                        {
                            var next = TryReadIdentifier(query, tokens, cursor + 1, out var end);
                            if (next.Length > 0)
                            {
                                tables.Add(next);
                            }

                            cursor = end;
                            continue;
                        }

                        cursor++;
                    }
                }
            }
        }

        return tables;
    }

    public static string? ExtractWhere(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var tokens = PgWireSql.Significant(query);
        var where = FindTopLevelWord(tokens, query, "WHERE", 0);
        if (where < 0)
        {
            return null;
        }

        var stop = tokens.Count;
        var depth = 0;
        for (var i = where + 1; i < tokens.Count; i++)
        {
            var text = tokens[i].Text(query);
            if (text == "(")
            {
                depth++;
            }
            else if (text == ")")
            {
                depth--;
            }
            else if (depth == 0 && (tokens[i].Is(query, "ORDER") || tokens[i].Is(query, "GROUP") ||
                                    tokens[i].Is(query, "LIMIT") || tokens[i].Is(query, "OFFSET") ||
                                    tokens[i].Is(query, "UNION") || tokens[i].Is(query, "HAVING")))
            {
                stop = i;
                break;
            }
        }

        var start = tokens[where].Start + tokens[where].Length;
        var end = stop < tokens.Count ? tokens[stop].Start : query.Length;
        return query[start..end].Trim().TrimEnd(';').Trim();
    }

    private static string? ExtractClause(string sql, int start)
    {
        var text = sql[start..].Trim().TrimEnd(';').Trim();
        return text.Length == 0 ? null : text;
    }

    private static string FindWriteWord(List<PgToken> tokens, string sql)
    {
        foreach (var token in tokens)
        {
            var word = token.Text(sql).ToUpperInvariant();
            if (word is "INSERT" or "UPDATE" or "DELETE" or "MERGE")
            {
                return word;
            }
        }

        return string.Empty;
    }

    private static string FindTableAfter(string sql, List<PgToken> tokens, string keyword)
    {
        var index = IndexOfWord(tokens, sql, keyword);
        return index >= 0 ? TryReadIdentifier(sql, tokens, index + 1, out _) : string.Empty;
    }

    private static int IndexOfWord(List<PgToken> tokens, string sql, string word, int start = 0)
    {
        for (var i = Math.Max(0, start); i < tokens.Count; i++)
        {
            if (tokens[i].Is(sql, word))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindTopLevelWord(List<PgToken> tokens, string sql, string word, int start)
    {
        var depth = 0;
        for (var i = Math.Max(0, start); i < tokens.Count; i++)
        {
            var text = tokens[i].Text(sql);
            if (text == "(")
            {
                depth++;
            }
            else if (text == ")")
            {
                depth--;
            }
            else if (depth == 0 && tokens[i].Is(sql, word))
            {
                return i;
            }
        }

        return -1;
    }

    private static string ReadIdentifier(string sql, List<PgToken> tokens, int index, out int next)
    {
        next = Math.Min(tokens.Count, index + 1);
        return TryReadIdentifier(sql, tokens, index, out next);
    }

    private static string TryReadIdentifier(string sql, List<PgToken> tokens, int index, out int next)
    {
        next = index;
        if (index < 0 || index >= tokens.Count)
        {
            return string.Empty;
        }

        var token = tokens[index];
        if (token.Kind is not (PgTokenKind.Word or PgTokenKind.QuotedName))
        {
            return string.Empty;
        }

        var name = Normalize(token.Text(sql));
        next = index + 1;

        // schema-qualified name: public.t / "public"."t"
        while (next + 1 < tokens.Count && tokens[next].Text(sql) == ".")
        {
            var nextToken = tokens[next + 1];
            if (nextToken.Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
            {
                name = Normalize(nextToken.Text(sql));
                next += 2;
            }
            else
            {
                break;
            }
        }

        return name;
    }

    private static IReadOnlyList<string> ReadSetColumns(string sql, List<PgToken> tokens, int start, int stop)
    {
        var columns = new List<string>();
        var end = stop >= 0 ? stop : tokens.Count;
        var expectColumn = true;
        var depth = 0;
        for (var i = start; i < end; i++)
        {
            var text = tokens[i].Text(sql);
            if (text == "(")
            {
                depth++;
                continue;
            }

            if (text == ")")
            {
                depth--;
                continue;
            }

            if (depth == 0 && text == ",")
            {
                expectColumn = true;
                continue;
            }

            if (depth == 0 && expectColumn && tokens[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
            {
                columns.Add(Normalize(text));
                expectColumn = false;
            }
        }

        return columns;
    }

    private static string Normalize(string identifier)
    {
        var name = identifier.Trim();
        if (name.Length >= 2 && ((name[0] == '"' && name[^1] == '"') ||
                                 (name[0] == '`' && name[^1] == '`') ||
                                 (name[0] == '[' && name[^1] == ']')))
        {
            name = name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
        }

        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }
}
