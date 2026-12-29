// <copyright file="PgCatalogQuery.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

using SharpCoreDB.Server.Core;
using System.Globalization;
using System.Text;

/// <summary>A table or view named in a FROM / JOIN source position.</summary>
/// <param name="Schema">The schema qualifier, or <see langword="null"/> when the source is unqualified.</param>
/// <param name="Name">The source's local name.</param>
internal readonly record struct PgTableSource(string? Schema, string Name);

/// <summary>
/// Rewrites PostgreSQL catalog queries so the engine executes them over the catalog rows built by
/// <see cref="PgCatalogModel"/>: sources become derived VALUES tables, catalog functions become CASE
/// expressions over the metadata, and the array shapes client tools use are expanded to ordinary SQL.
/// </summary>
internal static class PgCatalogQuery
{
    private static readonly HashSet<string> BooleanColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "relhasindex", "relisshared", "relhasrules", "relhastriggers", "relhassubclass", "relrowsecurity",
        "relforcerowsecurity", "relispopulated", "relispartition", "attbyval", "attnotnull", "atthasdef",
        "atthasmissing", "attisdropped", "attislocal", "typbyval", "typispreferred", "typisdefined", "typnotnull",
        "indisunique", "indnullsnotdistinct", "indisprimary", "indisexclusion", "indimmediate", "indisclustered",
        "indisvalid", "indcheckxmin", "indisready", "indislive", "indisreplident", "condeferrable", "condeferred",
        "convalidated", "conislocal", "connoinherit", "tgisinternal", "tgdeferrable", "tginitdeferred", "prosecdef",
        "proleakproof", "proisstrict", "proretset", "datistemplate", "datallowconn", "rolsuper", "rolinherit",
        "rolcreaterole", "rolcreatedb", "rolcanlogin", "rolreplication", "rolbypassrls", "usesuper", "usecreatedb",
        "userepl", "usebypassrls", "hasindexes", "hasrules", "hastriggers", "rowsecurity",
    };

    private static readonly string[] ReservedAliasWords =
    [
        "ON", "WHERE", "JOIN", "LEFT", "RIGHT", "FULL", "INNER", "CROSS", "NATURAL", "GROUP", "ORDER", "HAVING",
        "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "RETURNING", "SET", "USING", "WINDOW", "FETCH", "FOR",
        "AS", "AND", "OR", "LATERAL",
    ];

    public static bool TryRewrite(string sql, PgCatalogModel model, out string rewritten)
    {
        rewritten = sql;
        if (!ContainsSource(sql, model))
        {
            return false;
        }

        rewritten = RewriteCore(sql, model);
        return true;
    }

    private static string RewriteCore(string sql, PgCatalogModel model)
    {
        string text = RewriteArrayToString(sql, model);
        text = RewriteUnnest(text);
        text = RewriteFunctions(text, model);
        text = RewriteAny(text);
        text = RewriteNot(text);
        return RewriteSources(text, model);
    }

    private static bool ContainsSource(string sql, PgCatalogModel model) =>
        GetTableSources(sql).Any(source => ResolveModelSource(source, model) is not null);

    internal static string? ResolveModelSource(PgTableSource source, PgCatalogModel model)
    {
        if (source.Schema is not null)
        {
            if (source.Schema.Equals("pg_catalog", StringComparison.OrdinalIgnoreCase))
            {
                return model.Tables.ContainsKey(source.Name) ? source.Name : null;
            }

            if (source.Schema.Equals("information_schema", StringComparison.OrdinalIgnoreCase))
            {
                var key = PgCatalogModel.InformationSchemaPrefix + source.Name;
                return model.Tables.ContainsKey(key) ? key : null;
            }

            return null;
        }

        return model.Tables.ContainsKey(source.Name) ? source.Name : null;
    }

    /// <summary>
    /// Lists the table or view names in FROM / JOIN source positions, ignoring comments and string literals as
    /// PostgreSQL's lexer does (through <see cref="PgWireSql"/>). Commas inside a FROM clause and subqueries are
    /// included; the same name in a WHERE clause, comment or literal is not a source.
    /// </summary>
    internal static List<PgTableSource> GetTableSources(string sql)
    {
        var tokens = PgWireSql.Significant(sql);
        var sources = new List<PgTableSource>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != PgTokenKind.Word)
            {
                continue;
            }

            if (token.Is(sql, "FROM"))
            {
                ReadFromClause(sql, tokens, i + 1, sources);
                continue;
            }

            if (!token.Is(sql, "JOIN"))
            {
                continue;
            }

            var next = i + 1;
            SkipSourceModifiers(sql, tokens, ref next);
            if (TryReadTableSource(sql, tokens, ref next, out var joined))
            {
                sources.Add(joined);
            }
        }

        return sources.Distinct().ToList();
    }

    private static void ReadFromClause(string sql, List<PgToken> tokens, int start, List<PgTableSource> sources)
    {
        var depth = 0;
        var expectingSource = true;
        for (var i = start; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == PgTokenKind.Symbol)
            {
                switch (sql[token.Start])
                {
                    case '(':
                        if (depth == 0)
                        {
                            expectingSource = false;
                        }

                        depth++;
                        continue;
                    case ')' when depth == 0:
                        return;
                    case ')':
                        depth--;
                        continue;
                    case ',' when depth == 0:
                        expectingSource = true;
                        continue;
                    case ';' when depth == 0:
                        return;
                    default:
                        continue;
                }
            }

            if (depth > 0)
            {
                continue;
            }

            if (token.Is(sql, "JOIN"))
            {
                expectingSource = true;
                continue;
            }

            if (IsFromClauseBoundary(sql, token))
            {
                return;
            }

            if (!expectingSource)
            {
                continue;
            }

            if (token.Kind == PgTokenKind.Word && (token.Is(sql, "ONLY") || token.Is(sql, "LATERAL")))
            {
                continue;
            }

            if (TryReadTableSource(sql, tokens, ref i, out var source))
            {
                sources.Add(source);
            }

            expectingSource = false;
        }
    }

    private static void SkipSourceModifiers(string sql, List<PgToken> tokens, ref int index)
    {
        while (index < tokens.Count && tokens[index].Kind == PgTokenKind.Word &&
               (tokens[index].Is(sql, "ONLY") || tokens[index].Is(sql, "LATERAL")))
        {
            index++;
        }
    }

    private static bool TryReadTableSource(string sql, List<PgToken> tokens, ref int index, out PgTableSource source)
    {
        source = default;
        if (index >= tokens.Count)
        {
            return false;
        }

        var token = tokens[index];
        if (token.Kind is not (PgTokenKind.Word or PgTokenKind.QuotedName))
        {
            return false;
        }

        var first = Identifier(sql, token);
        if (token.Kind == PgTokenKind.Word && IsSourceKeyword(first))
        {
            return false;
        }

        if (index + 2 < tokens.Count &&
            tokens[index + 1].Kind == PgTokenKind.Symbol && sql[tokens[index + 1].Start] == '.' &&
            tokens[index + 2].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
        {
            source = new PgTableSource(first, Identifier(sql, tokens[index + 2]));
            index += 2;
            return true;
        }

        source = new PgTableSource(null, first);
        return true;
    }

    private static string Identifier(string sql, PgToken token)
    {
        var text = token.Text(sql);
        if (token.Kind != PgTokenKind.QuotedName || text.Length < 2)
        {
            return text;
        }

        return text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
    }

    private static bool IsFromClauseBoundary(string sql, PgToken token) =>
        token.Is(sql, "WHERE") || token.Is(sql, "GROUP") || token.Is(sql, "HAVING") ||
        token.Is(sql, "ORDER") || token.Is(sql, "LIMIT") || token.Is(sql, "OFFSET") ||
        token.Is(sql, "FETCH") || token.Is(sql, "FOR") || token.Is(sql, "UNION") ||
        token.Is(sql, "INTERSECT") || token.Is(sql, "EXCEPT") || token.Is(sql, "WINDOW") ||
        token.Is(sql, "RETURNING");

    private static bool IsSourceKeyword(string word) =>
        word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("USING", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("VALUES", StringComparison.OrdinalIgnoreCase);

    private static string RewriteSources(string sql, PgCatalogModel model)
    {
        var output = new StringBuilder(sql.Length * 3);
        string previous = string.Empty;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                int end = QuotedEnd(sql, i);
                output.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (!char.IsLetter(c) && c != '_')
            {
                output.Append(c);
                if (!char.IsWhiteSpace(c)) previous = c.ToString();
                i++;
                continue;
            }

            int start = i;
            while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
            string word = sql[start..i];
            string lower = word.ToLowerInvariant();
            bool afterFrom = previous.Equals("FROM", StringComparison.OrdinalIgnoreCase) || previous.Equals("JOIN", StringComparison.OrdinalIgnoreCase);
            if (afterFrom && lower is "pg_catalog" or "information_schema")
            {
                int dot = SkipSpace(sql, i);
                if (dot < sql.Length && sql[dot] == '.')
                {
                    int next = SkipSpace(sql, dot + 1);
                    int nameEnd = ReadWord(sql, next);
                    string source = sql[next..nameEnd].ToLowerInvariant();
                    string key = lower == "pg_catalog" ? source : PgCatalogModel.InformationSchemaPrefix + source;
                    if (model.Tables.TryGetValue(key, out var table))
                    {
                        output.Append(Derived(table)).Append(SourceAlias(sql, nameEnd, source));
                        i = nameEnd;
                        previous = "source";
                        continue;
                    }
                }
            }

            if (afterFrom && model.Tables.TryGetValue(lower, out var direct))
            {
                output.Append(Derived(direct)).Append(SourceAlias(sql, i, lower));
                previous = "source";
                continue;
            }

            output.Append(word);
            previous = word;
        }

        return output.ToString();
    }

    private static string Derived(PgCatalogTable table)
    {
        if (table.Rows.Count == 0)
        {
            return "(SELECT " + string.Join(", ", table.Columns.Select(static c => $"NULL AS {Quote(c)}")) + " WHERE 1 = 0)";
        }

        string cols = string.Join(", ", table.Columns.Select(Quote));
        string rows = string.Join(", ", table.Rows.Select(row =>
            "(" + string.Join(", ", table.Columns.Select(c => Literal(row.GetValueOrDefault(c), c))) + ")"));
        return "(SELECT " + cols + " FROM (VALUES " + rows + ") AS _pg_rows(" + cols + "))";
    }

    private static string SourceAlias(string sql, int afterName, string source)
    {
        string quoted = " AS " + Quote(source);
        int at = SkipSpace(sql, afterName);
        if (at >= sql.Length || sql[at] is ')' or ',' or ';') return quoted;
        if (sql.AsSpan(at).StartsWith("AS", StringComparison.OrdinalIgnoreCase) &&
            (at + 2 >= sql.Length || !IsWordChar(sql[at + 2]))) return string.Empty;
        if (!char.IsLetter(sql[at]) && sql[at] != '_') return quoted;
        int end = ReadWord(sql, at);
        return ReservedAliasWords.Contains(sql[at..end], StringComparer.OrdinalIgnoreCase) ? quoted : string.Empty;
    }

    private static string Literal(object? value, string column)
    {
        if (BooleanColumns.Contains(column))
        {
            value = value switch
            {
                bool b => b,
                string s when s.Equals("t", StringComparison.OrdinalIgnoreCase) || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" => true,
                _ => false,
            };
        }

        return value switch
        {
            null or DBNull => "NULL",
            bool b => b ? "TRUE" : "FALSE",
            string s => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
            byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
            _ => "'" + value.ToString()!.Replace("'", "''", StringComparison.Ordinal) + "'",
        };
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int ReadWord(string sql, int at)
    {
        int i = at;
        while (i < sql.Length && IsWordChar(sql[i])) i++;
        return i;
    }

    private static int SkipSpace(string sql, int at)
    {
        while (at < sql.Length && char.IsWhiteSpace(sql[at])) at++;
        return at;
    }

    private static int QuotedEnd(string sql, int start)
    {
        char quote = sql[start];
        char close = quote == '[' ? ']' : quote;
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != close)
            {
                i++;
                continue;
            }

            if (close != ']' && i + 1 < sql.Length && sql[i + 1] == close)
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return sql.Length;
    }

    private static string RewriteArrayToString(string sql, PgCatalogModel model)
    {
        var output = new StringBuilder(sql.Length + 64);
        int copied = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (!startsWord(sql, i, "array_to_string"))
            {
                i++;
                continue;
            }

            int open = SkipSpace(sql, i + "array_to_string".Length);
            if (open >= sql.Length || sql[open] != '(')
            {
                i += "array_to_string".Length;
                continue;
            }

            int close = MatchingClose(sql, open);
            if (close < 0)
            {
                break;
            }

            var args = SplitArgs(sql[(open + 1)..close]);
            if (args.Count >= 2 && TryArraySubquery(args[0], out string inner))
            {
                string rewrittenInner = AddFirstColumnAlias(RewriteCore(inner, model), "_pgv");
                string replacement = $"(SELECT GROUP_CONCAT(_pgv, {args[1].Trim()}) FROM ({rewrittenInner}) AS _pg_arr)";
                output.Append(sql, copied, i - copied).Append(replacement);
                copied = close + 1;
                i = close + 1;
                continue;
            }

            i = close + 1;
        }

        if (copied == 0) return sql;
        return output.Append(sql, copied, sql.Length - copied).ToString();
    }

    private static bool TryArraySubquery(string text, out string query)
    {
        query = string.Empty;
        string t = text.Trim();
        if (!startsWord(t, 0, "array")) return false;
        int open = SkipSpace(t, 5);
        if (open >= t.Length || t[open] != '(') return false;
        int close = MatchingClose(t, open);
        if (close != t.Length - 1) return false;
        query = t[(open + 1)..close].Trim();
        return query.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
    }

    private static string AddFirstColumnAlias(string query, string alias)
    {
        string trimmed = query.Trim();
        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) return trimmed;
        int from = IndexOfWord(trimmed, "FROM", 6);
        if (from < 0) return trimmed;
        string list = trimmed[6..from].Trim();
        int comma = TopLevelComma(list);
        string first = comma >= 0 ? list[..comma] : list;
        string rest = comma >= 0 ? list[comma..] : string.Empty;
        int asAt = first.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
        if (asAt > 0) first = first[..asAt];
        return $"SELECT {first.Trim()} AS {alias}{rest} {trimmed[from..]}";
    }

    private static string RewriteUnnest(string sql)
    {
        var output = new StringBuilder(sql.Length + 128);
        int copied = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (!startsWord(sql, i, "unnest"))
            {
                i++;
                continue;
            }

            int open = SkipSpace(sql, i + 6);
            if (open >= sql.Length || sql[open] != '(')
            {
                i += 6;
                continue;
            }

            int close = MatchingClose(sql, open);
            if (close < 0) break;
            string expression = sql[(open + 1)..close].Trim();
            int at = SkipSpace(sql, close + 1);
            bool ordinality = false;
            if (sql.AsSpan(at).StartsWith("WITH", StringComparison.OrdinalIgnoreCase) &&
                IsBoundary(sql, at + 4))
            {
                int ord = SkipSpace(sql, at + 4);
                if (sql.AsSpan(ord).StartsWith("ORDINALITY", StringComparison.OrdinalIgnoreCase) &&
                    IsBoundary(sql, ord + 10))
                {
                    ordinality = true;
                    at = SkipSpace(sql, ord + 10);
                }
            }

            if (sql.AsSpan(at).StartsWith("AS", StringComparison.OrdinalIgnoreCase) && IsBoundary(sql, at + 2))
                at = SkipSpace(sql, at + 2);
            int aliasEnd = ReadWord(sql, at);
            string alias = aliasEnd > at ? sql[at..aliasEnd] : "unnest";
            at = SkipSpace(sql, aliasEnd);
            string col1 = "unnest";
            string col2 = "ordinality";
            if (at < sql.Length && sql[at] == '(')
            {
                int colClose = MatchingClose(sql, at);
                if (colClose > at)
                {
                    var cols = SplitArgs(sql[(at + 1)..colClose]);
                    if (cols.Count > 0) col1 = cols[0].Trim();
                    if (cols.Count > 1) col2 = cols[1].Trim();
                    aliasEnd = colClose + 1;
                }
            }

            string split = "(WITH RECURSIVE _pg_u AS (" +
                $"SELECT 1 AS ord, ({expression}) AS rest " +
                "UNION ALL SELECT ord + 1, substr(rest, instr(rest, ' ') + 1) FROM _pg_u WHERE length(rest) > 1) " +
                $"SELECT substr(rest, 1, instr(rest, ' ') - 1) AS {Quote(col1)}" +
                (ordinality ? $", ord AS {Quote(col2)}" : string.Empty) +
                $" FROM _pg_u WHERE length(rest) > 1) AS {Quote(alias)}";
            output.Append(sql, copied, i - copied).Append(split);
            copied = aliasEnd;
            i = aliasEnd;
        }

        if (copied == 0) return sql;
        return output.Append(sql, copied, sql.Length - copied).ToString();
    }

    private static string RewriteFunctions(string sql, PgCatalogModel model)
    {
        var output = new StringBuilder(sql.Length + 128);
        int copied = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (!char.IsLetter(c) && c != '_')
            {
                i++;
                continue;
            }

            int start = i;
            while (i < sql.Length && IsWordChar(sql[i])) i++;
            int open = SkipSpace(sql, i);
            if (open >= sql.Length || sql[open] != '(')
            {
                continue;
            }

            int close = MatchingClose(sql, open);
            if (close < 0) break;
            string name = sql[start..i].ToLowerInvariant();
            string content = sql[(open + 1)..close];
            var args = SplitArgs(content);
            string? replacement = null;
            if (name == "format_type" && args.Count >= 1) replacement = FormatTypeCase(args[0]);
            else if (name == "pg_get_expr" && args.Count >= 1) replacement = $"({args[0]})";
            else if (name == "pg_get_indexdef" && args.Count >= 1) replacement = DefCase(args[0], model, "pg_index", "indexrelid", "idx");
            else if (name == "pg_get_constraintdef" && args.Count >= 1) replacement = DefCase(args[0], model, "pg_constraint", "oid", "con");
            else if (name == "pg_get_viewdef" && args.Count >= 1) replacement = ViewDefCase(args[0], model);
            else if (name == "pg_get_triggerdef" && args.Count >= 1) replacement = DefCase(args[0], model, "pg_trigger", "oid", "trg");
            else if (name == "pg_get_functiondef" && args.Count >= 1) replacement = DefCase(args[0], model, "pg_proc", "oid", "proc");
            else if (name == "pg_get_function_identity_arguments" && args.Count >= 1) replacement = DefCase(args[0], model, "pg_proc", "oid", "procargs");
            else if (name is "pg_get_serial_sequence" or "pg_get_partkeydef" or "obj_description" or "col_description") replacement = "NULL";
            else if (name == "pg_get_userbyid") replacement = "'admin'";
            else if (name == "pg_encoding_to_char") replacement = "'UTF8'";
            else if (name is "pg_table_is_visible" or "pg_type_is_visible" or "pg_function_is_visible" or "pg_relation_is_visible") replacement = "TRUE";
            else if (name.StartsWith("has_", StringComparison.Ordinal) && name.Contains("_privilege", StringComparison.Ordinal)) replacement = "TRUE";
            else if (name == "quote_ident" && args.Count == 1) replacement = QuoteIdentCase(RewriteFunctions(args[0].Trim(), model));
            else if (name == "current_schemas") replacement = "'{public}'";
            else if (name == "array_position" && args.Count >= 2)
                replacement = $"(CASE WHEN instr(',' || CAST({args[0].Trim()} AS TEXT) || ',', ',' || CAST({args[1].Trim()} AS TEXT) || ',') = 0 THEN NULL ELSE instr(',' || CAST({args[0].Trim()} AS TEXT) || ',', ',' || CAST({args[1].Trim()} AS TEXT) || ',') END)";

            if (replacement is not null)
            {
                int from = Math.Max(copied, QualifierStart(sql, start));
                output.Append(sql, copied, from - copied).Append(replacement);
                copied = close + 1;
                i = close + 1;
                continue;
            }

            string inner = RewriteFunctions(content, model);
            if (inner != content)
            {
                output.Append(sql, copied, open - copied + 1).Append(inner).Append(')');
                copied = close + 1;
                i = close + 1;
            }
            else
            {
                i = close + 1;
            }
        }

        if (copied == 0) return sql;
        return output.Append(sql, copied, sql.Length - copied).ToString();
    }



    /// <summary>
    /// Where a <c>pg_catalog.</c> qualifier in front of the function name at <paramref name="nameStart"/> begins, so a
    /// replaced call such as pgAdmin's <c>pg_catalog.pg_get_userbyid(relowner)</c> leaves no dangling qualifier;
    /// <paramref name="nameStart"/> itself when the name is unqualified.
    /// </summary>
    private static int QualifierStart(string sql, int nameStart)
    {
        const string Qualifier = "pg_catalog";
        int at = nameStart - 1;
        while (at >= 0 && char.IsWhiteSpace(sql[at])) at--;
        if (at < 0 || sql[at] != '.') return nameStart;
        at--;
        while (at >= 0 && char.IsWhiteSpace(sql[at])) at--;
        int begin = at - Qualifier.Length + 1;
        if (begin < 0 || !sql.AsSpan(begin, Qualifier.Length).Equals(Qualifier, StringComparison.OrdinalIgnoreCase)) return nameStart;
        return begin > 0 && IsWordChar(sql[begin - 1]) ? nameStart : begin;
    }

    /// <summary>
    /// PostgreSQL's <c>quote_ident</c> as an expression: a plain lower-case word that is not reserved stays as it is, any
    /// other name is double-quoted with its quotes doubled, and NULL stays NULL.
    /// </summary>
    private static string QuoteIdentCase(string expression)
    {
        string name = $"({expression})";
        string reserved = string.Join(", ", PgCatalogModel.ReservedWords.Order(StringComparer.Ordinal).Select(static word => $"'{word}'"));
        return $"(CASE WHEN {name} IS NULL THEN NULL " +
            $"WHEN {name} = '' OR {name} GLOB '*[^a-z0-9_$]*' OR {name} GLOB '[0-9$]*' OR {name} IN ({reserved}) " +
            $"THEN '\"' || replace({name}, '\"', '\"\"') || '\"' ELSE {name} END)";
    }

    private static string DefCase(string expression, PgCatalogModel model, string tableName, string oidColumn, string kind)
    {
        if (!model.Tables.TryGetValue(tableName, out var table)) return "''";
        var cases = new StringBuilder();
        foreach (var row in table.Rows)
        {
            string oid = row.GetValueOrDefault(oidColumn)?.ToString() ?? string.Empty;
            string? definition = model.Def(kind, oid);
            if (definition is null) continue;
            cases.Append(" WHEN ").Append(expression).Append(" = '").Append(oid).Append("' THEN '")
                .Append(definition.Replace("'", "''", StringComparison.Ordinal)).Append('\'');
        }

        return cases.Length == 0 ? "''" : $"CASE{cases} ELSE '' END";
    }

    private static string ViewDefCase(string expression, PgCatalogModel model)
    {
        if (!model.Tables.TryGetValue("pg_class", out var table)) return "''";
        var cases = new StringBuilder();
        foreach (var row in table.Rows)
        {
            string kind = row.GetValueOrDefault("relkind")?.ToString() ?? string.Empty;
            if (kind is not ("v" or "m")) continue;
            string oid = row.GetValueOrDefault("oid")?.ToString() ?? string.Empty;
            string? definition = model.Def("view", oid);
            if (definition is null) continue;
            cases.Append(" WHEN ").Append(expression).Append(" = '").Append(oid).Append("' THEN '")
                .Append(definition.Replace("'", "''", StringComparison.Ordinal)).Append('\'');
        }

        return cases.Length == 0 ? "''" : $"CASE{cases} ELSE '' END";
    }

    private static string FormatTypeCase(string expression)
    {
        const string types = " WHEN {0} = 16 THEN 'boolean' WHEN {0} = 17 THEN 'bytea'" +
            " WHEN {0} = 20 THEN 'bigint' WHEN {0} = 21 THEN 'smallint'" +
            " WHEN {0} = 23 THEN 'integer' WHEN {0} = 25 THEN 'text'" +
            " WHEN {0} = 114 THEN 'json' WHEN {0} = 700 THEN 'real'" +
            " WHEN {0} = 701 THEN 'double precision' WHEN {0} = 705 THEN 'unknown'" +
            " WHEN {0} = 1042 THEN 'character' WHEN {0} = 1043 THEN 'character varying'" +
            " WHEN {0} = 1082 THEN 'date' WHEN {0} = 1083 THEN 'time without time zone'" +
            " WHEN {0} = 1114 THEN 'timestamp without time zone' WHEN {0} = 1184 THEN 'timestamp with time zone'" +
            " WHEN {0} = 1700 THEN 'numeric' WHEN {0} = 2950 THEN 'uuid' WHEN {0} = 3802 THEN 'jsonb'";
        return $"CASE{string.Format(CultureInfo.InvariantCulture, types, expression)} ELSE 'text' END";
    }

    private static string RewriteAny(string sql)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?<![\w.])(?<l>[A-Za-z_][\w.""]*)\s*=\s*ANY\s*\(\s*(?<a>[A-Za-z_][\w.""]*)\s*\)",
            static m => $"instr(',' || CAST({m.Groups["l"].Value} AS TEXT) || ',', ',' || CAST({m.Groups["a"].Value} AS TEXT) || ',') > 0",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
    }

    private static string RewriteNot(string sql)
    {
        // The engine's scalar expression parser does not read a unary NOT as a value in a select list
        // (NOT a.attnotnull), while tools select it; write it as a searched CASE instead.
        return System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?<!IS\s)\bNOT\s+(?!(?:NULL|EXISTS|IN|LIKE|BETWEEN|TRUE|FALSE)\b)(?<ref>[A-Za-z_][\w.]*)",
            static m => $"CASE WHEN {m.Groups["ref"].Value} THEN FALSE ELSE TRUE END",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
    }


    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The model key of a source a DeriveColumns pattern matched: group 1 the information_schema qualifier, group 2 the name.</summary>
    private static string SourceKey(System.Text.RegularExpressions.Match match) =>
        match.Groups[1].Success ? PgCatalogModel.InformationSchemaPrefix + match.Groups[2].Value : match.Groups[2].Value;

    internal static List<string> DeriveColumns(string sql, PgCatalogModel model)
    {
        string trimmed = sql.Trim();
        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            return model.Tables.TryGetValue("pg_class", out var fallback) ? fallback.Columns : [];
        int from = IndexOfWord(trimmed, "FROM", 6);
        string list = from > 0 ? trimmed[6..from].Trim() : trimmed[6..].Trim();
        var result = new List<string>();
        foreach (string raw in SplitArgs(list))
        {
            string item = raw.Trim();
            if (item == "*")
            {
                var match = System.Text.RegularExpressions.Regex.Match(sql, @"\bFROM\s+(?:pg_catalog\.|(information_schema)\.)?(\w+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase, RegexTimeout);
                if (match.Success && model.Tables.TryGetValue(SourceKey(match), out var table))
                    result.AddRange(table.Columns);
                continue;
            }

            if (item.EndsWith(".*", StringComparison.Ordinal))
            {
                string alias = item[..^2].Trim('"');
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(sql, @"\b(?:FROM|JOIN)\s+(?:pg_catalog\.|(information_schema)\.)?(\w+)(?:\s+(?:AS\s+)?(\w+))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase, RegexTimeout))
                {
                    if ((m.Groups[3].Success && m.Groups[3].Value.Equals(alias, StringComparison.OrdinalIgnoreCase)) ||
                        m.Groups[2].Value.Equals(alias, StringComparison.OrdinalIgnoreCase))
                    {
                        if (model.Tables.TryGetValue(SourceKey(m), out var table)) result.AddRange(table.Columns);
                        break;
                    }
                }

                continue;
            }

            int asAt = LastTopLevelAs(item);
            if (asAt > 0)
            {
                result.Add(item[(asAt + 4)..].Trim().Trim('"'));
                continue;
            }

            string bare = item.Trim('"');
            int dot = bare.LastIndexOf('.');
            if (dot >= 0) bare = bare[(dot + 1)..].Trim('"');
            if (IsPlainName(bare))
            {
                result.Add(bare);
                continue;
            }

            int space = item.LastIndexOf(' ');
            if (space > 0 && IsPlainName(item[(space + 1)..].Trim('"')))
                result.Add(item[(space + 1)..].Trim('"'));
            else
                result.Add(item);
        }

        return result;
    }

    private static int LastTopLevelAs(string item)
    {
        var match = System.Text.RegularExpressions.Regex.Match(item, @"\s+AS\s+(""[^""]+""|\w+)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase, RegexTimeout);
        return match.Success ? match.Index : -1;
    }

    private static bool IsPlainName(string text) =>
        text.Length > 0 && text.All(IsWordChar);

    private static bool startsWord(string sql, int at, string word)
    {
        if (at + word.Length > sql.Length) return false;
        if (!sql.AsSpan(at, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase)) return false;
        return (at == 0 || !IsWordChar(sql[at - 1])) && (at + word.Length >= sql.Length || !IsWordChar(sql[at + word.Length]));
    }

    private static bool IsBoundary(string sql, int at) => at >= sql.Length || !IsWordChar(sql[at]);

    private static int MatchingClose(string sql, int open)
    {
        int depth = 0;
        int i = open;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
            i++;
        }

        return -1;
    }

    private static List<string> SplitArgs(string text)
    {
        var list = new List<string>();
        int depth = 0;
        int start = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(text, i);
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0)
            {
                list.Add(text[start..i]);
                start = i + 1;
            }

            i++;
        }

        list.Add(text[start..]);
        return list;
    }

    private static int IndexOfWord(string sql, string word, int from)
    {
        int i = from;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (startsWord(sql, i, word)) return i;
            i++;
        }

        return -1;
    }

    private static int TopLevelComma(string text)
    {
        int depth = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`')
            {
                i = QuotedEnd(text, i);
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0) return i;
            i++;
        }

        return -1;
    }
}
