// <copyright file="PgCatalogResultTypes.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

using System.Globalization;
using System.Text;

/// <summary>
/// The PostgreSQL type of each result column of a catalog query, read from the client's own SQL and the catalog's
/// column types (<see cref="PgCatalogTypes"/>): a column reference, plain, qualified, aliased or through a derived
/// table or scalar subquery, keeps its source column's type; an expression whose result type is known gets it
/// (<c>count(*)</c> int8, a cast its target, a comparison bool, <c>format_type</c> text, <c>has_*_privilege</c> bool);
/// anything else is text, as every catalog column was before. The types depend on the SQL alone, never on the rows, so
/// a Describe and the Execute after it agree.
/// </summary>
internal static class PgCatalogResultTypes
{
    private const string Select = "SELECT";
    private const string As = "AS";
    private const string End = "END";
    private const string Case = "CASE";
    private const string Then = "THEN";
    private const string Else = "ELSE";
    private const string Null = "NULL";
    private const string UnnamedColumn = "?column?";

    private static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "ORDER", "LIMIT", "OFFSET", "HAVING", "UNION", "INTERSECT", "EXCEPT", "WINDOW", "FETCH", "FOR",
    };

    private static readonly HashSet<string> NotAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ON", "WHERE", "JOIN", "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "NATURAL", "GROUP", "ORDER", "HAVING",
        "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "USING", "WINDOW", "FETCH", "FOR", "AS", "AND", "OR", "NOT",
        "LATERAL", "IS", Null, "TRUE", "FALSE", End, Then, Else, "WHEN", Case, "IN", "LIKE", "ILIKE", "BETWEEN",
        "DISTINCT", "WITH", "ORDINALITY", "ASC", "DESC",
    };

    private static readonly HashSet<string> BooleanOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "=", "<>", "!=", "<", ">", "<=", ">=", "AND", "OR", "IS", "LIKE", "ILIKE", "IN", "BETWEEN",
    };

    private static readonly HashSet<string> SessionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "current_user", "session_user", "current_role", "current_schema", "current_catalog", "user",
    };

    private static readonly HashSet<string> SameTypeFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "min", "max", "coalesce", "nullif", "greatest", "least",
    };

    private static readonly Dictionary<string, int> FunctionTypes = BuildFunctionTypes();

    private enum Kind
    {
        Word,
        Quoted,
        Str,
        Num,
        Param,
        Sym,
        Group,
    }

    /// <summary>
    /// The type OID of each of <paramref name="columns"/>, the result columns of <paramref name="sql"/>: by position
    /// when the select list describes as many columns, otherwise by name from the sources it reads.
    /// </summary>
    public static List<int> Infer(string sql, PgCatalogModel model, IReadOnlyList<string> columns)
    {
        var query = Parse(sql, model, null);
        if (query is null)
        {
            return [.. columns.Select(static _ => PgCatalogTypes.Text)];
        }

        var described = query.Describe();
        if (described.Count == columns.Count)
        {
            return [.. described.Select(static c => c.Type)];
        }

        return [.. columns.Select(c => query.Scope.Lookup(null, c))];
    }

    private static Query? Parse(string sql, PgCatalogModel model, Scope? parent)
    {
        var tokens = Tokenize(sql);
        if (tokens.Count == 0 || !IsWord(tokens[0], Select))
        {
            return null;
        }

        int start = SkipDistinct(tokens, 1);
        int from = IndexOfWord(tokens, "FROM", start);
        int listEnd = from >= 0 ? from : ClauseEnd(tokens, start);
        var items = SplitOn(tokens, start, listEnd, ",");
        var scope = new Scope(parent);
        if (from >= 0)
        {
            ReadSources(tokens, from + 1, ClauseEnd(tokens, from + 1), model, scope);
        }

        return new Query(items, scope, model);
    }

    private static int SkipDistinct(List<Tok> tokens, int at)
    {
        if (at < tokens.Count && IsWord(tokens[at], "ALL")) return at + 1;
        if (at >= tokens.Count || !IsWord(tokens[at], "DISTINCT")) return at;
        at++;
        if (at + 1 < tokens.Count && IsWord(tokens[at], "ON") && tokens[at + 1].Kind == Kind.Group) at += 2;
        return at;
    }

    private static int ClauseEnd(List<Tok> tokens, int from)
    {
        for (int i = from; i < tokens.Count; i++)
        {
            if ((tokens[i].Kind == Kind.Word && ClauseWords.Contains(tokens[i].Text)) || IsSym(tokens[i], ";")) return i;
        }

        return tokens.Count;
    }

    /// <summary>Reads the FROM clause's sources into <paramref name="scope"/>: catalog tables, derived tables and functions, each under its alias.</summary>
    private static void ReadSources(List<Tok> tokens, int from, int end, PgCatalogModel model, Scope scope)
    {
        bool expectSource = true;
        int i = from;
        while (i < end)
        {
            var token = tokens[i];
            if (IsSym(token, ",") || IsWord(token, "JOIN"))
            {
                expectSource = true;
                i++;
                continue;
            }

            if (!expectSource)
            {
                i++;
                continue;
            }

            expectSource = false;
            if (IsWord(token, "LATERAL")) i++;
            i = ReadSource(tokens, i, end, model, scope);
        }
    }

    private static int ReadSource(List<Tok> tokens, int at, int end, PgCatalogModel model, Scope scope)
    {
        if (at >= end) return at;
        List<(string Name, int Type)> columns = [];
        string name = string.Empty;
        if (tokens[at].Kind == Kind.Group)
        {
            if (Parse(tokens[at].Text, model, scope) is { } inner) columns = inner.Describe();
            at++;
        }
        else if (tokens[at].Kind is Kind.Word or Kind.Quoted)
        {
            at = ReadNamedSource(tokens, at, end, model, out name, out columns);
        }

        if (at < end && IsWord(tokens[at], As)) at++;
        if (at < end && IsAliasName(tokens[at]))
        {
            name = tokens[at].Text;
            at++;
        }

        scope.Sources.Add(new Source(name, columns));
        return at;
    }

    /// <summary>A source named in FROM: a catalog table (<c>pg_catalog.pg_class</c>, <c>information_schema.columns</c>) or a function.</summary>
    private static int ReadNamedSource(List<Tok> tokens, int at, int end, PgCatalogModel model, out string name, out List<(string Name, int Type)> columns)
    {
        var parts = new List<string> { tokens[at].Text };
        at++;
        while (at + 1 < end && IsSym(tokens[at], ".") && tokens[at + 1].Kind is Kind.Word or Kind.Quoted)
        {
            parts.Add(tokens[at + 1].Text);
            at += 2;
        }

        name = parts[^1];
        columns = [];
        if (at < end && tokens[at].Kind == Kind.Group)
        {
            return at + 1; // a function in FROM (unnest(...)): its columns are not typed
        }

        if (model.Tables.TryGetValue(SourceKey(parts), out var table))
        {
            columns = [.. table.Columns.Select(c => (c, table.TypeOf(c) ?? PgCatalogTypes.Text))];
        }

        return at;
    }

    private static string SourceKey(List<string> parts)
    {
        string last = parts[^1].ToLowerInvariant();
        if (parts.Count < 2) return last;
        return parts[^2].Equals("information_schema", StringComparison.OrdinalIgnoreCase)
            ? PgCatalogModel.InformationSchemaPrefix + last
            : last;
    }

    private static bool IsAliasName(Tok token) =>
        token.Kind == Kind.Quoted || (token.Kind == Kind.Word && !NotAliases.Contains(token.Text));

    private static int TypeOf(List<Tok> expression, Scope scope, PgCatalogModel model)
    {
        if (expression.Count == 0) return PgCatalogTypes.Text;
        if (OperatorType(expression, scope, model) is { } type) return type;
        if (expression.Count == 1) return SingleType(expression[0], scope, model);
        if (expression.Count == 2 && expression[0].Kind == Kind.Word && expression[1].Kind == Kind.Group)
        {
            return FunctionType(expression[0].Text, expression[1].Text, scope, model);
        }

        return QualifiedReference(expression) is { } reference ? scope.Lookup(reference.Qualifier, reference.Column) : PgCatalogTypes.Text;
    }

    /// <summary>
    /// The type an expression's operator gives it: a cast its target, CASE its results' type, a comparison, NOT, EXISTS,
    /// AND or OR bool, a concatenation text; <see langword="null"/> when it has none of these.
    /// </summary>
    private static int? OperatorType(List<Tok> expression, Scope scope, PgCatalogModel model)
    {
        int cast = expression.FindLastIndex(static t => IsSym(t, "::"));
        if (cast >= 0) return PgCatalogTypes.OfTypeName(Render(expression, cast + 1, expression.Count));
        if (IsWord(expression[0], Case)) return CaseType(expression, scope, model);
        if (IsWord(expression[0], "NOT") || IsWord(expression[0], "EXISTS")) return PgCatalogTypes.Bool;
        if (expression.Exists(static t => t.Kind is Kind.Word or Kind.Sym && BooleanOperators.Contains(t.Text))) return PgCatalogTypes.Bool;
        return expression.Exists(static t => IsSym(t, "||")) ? PgCatalogTypes.Text : null;
    }

    private static (string Qualifier, string Column)? QualifiedReference(List<Tok> expression)
    {
        if (expression.Count < 3 || expression.Count % 2 == 0) return null;
        for (int i = 0; i < expression.Count; i++)
        {
            bool ok = i % 2 == 0 ? expression[i].Kind is Kind.Word or Kind.Quoted : IsSym(expression[i], ".");
            if (!ok) return null;
        }

        return (expression[^3].Text, expression[^1].Text);
    }

    private static int SingleType(Tok token, Scope scope, PgCatalogModel model) => token.Kind switch
    {
        Kind.Word when IsWord(token, "TRUE") || IsWord(token, "FALSE") => PgCatalogTypes.Bool,
        Kind.Word when IsWord(token, Null) => PgCatalogTypes.Text,
        Kind.Word when SessionNames.Contains(token.Text) => PgCatalogTypes.Name,
        Kind.Word or Kind.Quoted => scope.Lookup(null, token.Text),
        Kind.Num => NumberType(token.Text),
        Kind.Group => GroupType(token.Text, scope, model),
        _ => PgCatalogTypes.Text,
    };

    private static int NumberType(string number)
    {
        if (int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return PgCatalogTypes.Int4;
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? PgCatalogTypes.Int8 : PgCatalogTypes.Text;
    }

    private static int GroupType(string inner, Scope scope, PgCatalogModel model)
    {
        if (inner.TrimStart().StartsWith(Select, StringComparison.OrdinalIgnoreCase))
        {
            var described = Parse(inner, model, scope)?.Describe();
            return described is { Count: > 0 } ? described[0].Type : PgCatalogTypes.Text;
        }

        return TypeOf(Tokenize(inner), scope, model);
    }

    private static int FunctionType(string name, string arguments, Scope scope, PgCatalogModel model)
    {
        if (name.Equals("cast", StringComparison.OrdinalIgnoreCase))
        {
            var tokens = Tokenize(arguments);
            int asAt = tokens.FindLastIndex(static t => IsWord(t, As));
            return asAt >= 0 ? PgCatalogTypes.OfTypeName(Render(tokens, asAt + 1, tokens.Count)) : PgCatalogTypes.Text;
        }

        if (SameTypeFunctions.Contains(name))
        {
            var args = SplitOn(Tokenize(arguments), 0, -1, ",");
            return args.Count > 0 ? TypeOf(args[0], scope, model) : PgCatalogTypes.Text;
        }

        if (name.StartsWith("has_", StringComparison.OrdinalIgnoreCase) && name.EndsWith("_privilege", StringComparison.OrdinalIgnoreCase))
        {
            return PgCatalogTypes.Bool;
        }

        return FunctionTypes.GetValueOrDefault(name, PgCatalogTypes.Text);
    }

    /// <summary>A CASE expression's type: the one type of every THEN and ELSE result that is not NULL; text when they differ.</summary>
    private static int CaseType(List<Tok> expression, Scope scope, PgCatalogModel model)
    {
        var types = CaseResults(expression)
            .Where(static result => result.Count != 1 || !IsWord(result[0], Null))
            .Select(result => TypeOf(result, scope, model))
            .ToHashSet();
        return types.Count == 1 ? types.First() : PgCatalogTypes.Text;
    }

    private static List<List<Tok>> CaseResults(List<Tok> expression)
    {
        var results = new List<List<Tok>>();
        List<Tok>? current = null;
        int depth = 0;
        foreach (var token in expression)
        {
            int before = depth;
            depth += CaseDepthChange(token);
            if (before != 1 || !IsCaseBoundary(token))
            {
                current?.Add(token);
                continue;
            }

            if (current is { Count: > 0 }) results.Add(current);
            current = IsWord(token, Then) || IsWord(token, Else) ? [] : null;
        }

        return results;
    }

    private static int CaseDepthChange(Tok token)
    {
        if (IsWord(token, Case)) return 1;
        return IsWord(token, End) ? -1 : 0;
    }

    private static bool IsCaseBoundary(Tok token) =>
        IsWord(token, "WHEN") || IsWord(token, Then) || IsWord(token, Else) || IsWord(token, End);

    private static Dictionary<string, int> BuildFunctionTypes()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Add(int type, string names)
        {
            foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries)) map[name] = type;
        }

        Add(PgCatalogTypes.Int8, "count pg_relation_size pg_total_relation_size pg_table_size pg_indexes_size");
        Add(PgCatalogTypes.Int4, "length char_length character_length octet_length position strpos array_length array_position array_upper array_lower");
        Add(PgCatalogTypes.Bool, "bool_and bool_or every pg_table_is_visible pg_type_is_visible pg_function_is_visible pg_relation_is_visible pg_has_role");
        Add(PgCatalogTypes.Name, "current_schema current_database current_user session_user pg_get_userbyid pg_encoding_to_char");
        Add(PgCatalogTypes.Timestamptz, "now pg_postmaster_start_time");
        Add(PgCatalogTypes.Text,
            "version array_to_string string_agg group_concat format_type pg_get_expr pg_get_indexdef pg_get_constraintdef pg_get_viewdef " +
            "pg_get_triggerdef pg_get_functiondef pg_get_function_identity_arguments pg_get_function_arguments pg_get_function_result " +
            "pg_get_serial_sequence pg_get_partkeydef obj_description col_description shobj_description lower upper substring substr trim btrim ltrim rtrim " +
            "replace concat concat_ws quote_ident quote_literal format left right lpad rpad repeat to_char md5 regexp_replace split_part " +
            "translate initcap pg_size_pretty");
        return map;
    }

    // --------------- tokens ---------------

    private readonly record struct Tok(Kind Kind, string Text);

    private static bool IsWord(Tok token, string word) => token.Kind == Kind.Word && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSym(Tok token, string symbol) => token.Kind == Kind.Sym && token.Text == symbol;

    private static int IndexOfWord(List<Tok> tokens, string word, int from)
    {
        for (int i = from; i < tokens.Count; i++)
        {
            if (IsWord(tokens[i], word)) return i;
        }

        return -1;
    }

    /// <summary>The tokens from <paramref name="start"/> to <paramref name="end"/> (-1: the end) split on a top-level symbol.</summary>
    private static List<List<Tok>> SplitOn(List<Tok> tokens, int start, int end, string symbol)
    {
        if (end < 0) end = tokens.Count;
        var parts = new List<List<Tok>>();
        var current = new List<Tok>();
        for (int i = start; i < end; i++)
        {
            if (IsSym(tokens[i], symbol))
            {
                parts.Add(current);
                current = [];
                continue;
            }

            current.Add(tokens[i]);
        }

        if (current.Count > 0 || parts.Count > 0) parts.Add(current);
        return parts;
    }

    /// <summary>The tokens written back as text, a space only between two words: <c>character varying</c>, <c>int2[]</c>, <c>varchar(10)</c>.</summary>
    private static string Render(List<Tok> tokens, int start, int end)
    {
        var text = new StringBuilder();
        Kind? previous = null;
        for (int i = start; i < end; i++)
        {
            var token = tokens[i];
            if (previous is Kind.Word or Kind.Quoted && token.Kind is Kind.Word or Kind.Quoted) text.Append(' ');
            text.Append(token.Kind == Kind.Group ? "(" + token.Text + ")" : token.Text);
            previous = token.Kind;
        }

        return text.ToString();
    }

    /// <summary>The top-level tokens of <paramref name="sql"/>: a parenthesized part is one <see cref="Kind.Group"/> token holding its inside.</summary>
    private static List<Tok> Tokenize(string sql)
    {
        var tokens = new List<Tok>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                int newline = sql.IndexOf('\n', i);
                i = newline < 0 ? sql.Length : newline;
                continue;
            }

            int end = TokenEnd(sql, i);
            if (end > i) tokens.Add(MakeToken(sql, i, end));
            i = Math.Max(end, i + 1);
        }

        return tokens;
    }

    private static int TokenEnd(string sql, int at)
    {
        char c = sql[at];
        if (c is '\'' or '"') return QuotedEnd(sql, at);
        if (c == '(') return GroupEnd(sql, at);
        if (char.IsLetter(c) || c == '_') return WordEnd(sql, at);
        if (char.IsDigit(c)) return NumberEnd(sql, at);
        if (c is '$' or '@' && at + 1 < sql.Length && (char.IsLetterOrDigit(sql[at + 1]) || sql[at + 1] == '_')) return WordEnd(sql, at + 1);
        return SymbolEnd(sql, at);
    }

    private static Tok MakeToken(string sql, int start, int end)
    {
        char c = sql[start];
        string raw = sql[start..end];
        return c switch
        {
            '\'' => new Tok(Kind.Str, Unquote(raw, '\'')),
            '"' => new Tok(Kind.Quoted, Unquote(raw, '"')),
            '(' => new Tok(Kind.Group, raw.Length >= 2 && raw[^1] == ')' ? raw[1..^1] : raw[1..]),
            '$' or '@' => new Tok(Kind.Param, raw),
            _ when char.IsLetter(c) || c == '_' => new Tok(Kind.Word, raw),
            _ when char.IsDigit(c) => new Tok(Kind.Num, raw),
            _ => new Tok(Kind.Sym, raw),
        };
    }

    private static string Unquote(string raw, char quote)
    {
        string inner = raw.Length >= 2 && raw[^1] == quote ? raw[1..^1] : raw[1..];
        return inner.Replace(new string(quote, 2), quote.ToString(), StringComparison.Ordinal);
    }

    private static int QuotedEnd(string sql, int start)
    {
        char quote = sql[start];
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != quote)
            {
                i++;
            }
            else if (i + 1 < sql.Length && sql[i + 1] == quote)
            {
                i += 2;
            }
            else
            {
                return i + 1;
            }
        }

        return sql.Length;
    }

    private static int GroupEnd(string sql, int open)
    {
        int depth = 0;
        int i = open;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"')
            {
                i = QuotedEnd(sql, i);
                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i + 1;
            i++;
        }

        return sql.Length;
    }

    private static int WordEnd(string sql, int at)
    {
        int i = at;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
        return i;
    }

    private static int NumberEnd(string sql, int at)
    {
        int i = at;
        while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.')) i++;
        return i;
    }

    private static int SymbolEnd(string sql, int at)
    {
        if (at + 1 < sql.Length)
        {
            string pair = sql.Substring(at, 2);
            if (pair is "::" or "<>" or "!=" or "<=" or ">=" or "||") return at + 2;
        }

        return at + 1;
    }

    // --------------- scopes ---------------

    private sealed record Source(string Name, List<(string Name, int Type)> Columns)
    {
        public int? ColumnType(string column) =>
            Columns.Where(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase)).Select(static c => (int?)c.Type).FirstOrDefault();
    }

    /// <summary>A query's sources, and the enclosing query's for a correlated subquery.</summary>
    private sealed class Scope(Scope? parent)
    {
        public List<Source> Sources { get; } = [];

        public Source? Find(string name) => Sources.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>The type of a column reference: its qualifier's source, or the first source that has the column; text when none does.</summary>
        public int Lookup(string? qualifier, string column)
        {
            for (var scope = this; scope is not null; scope = scope.Parent)
            {
                if (scope.TypeIn(qualifier, column) is { } type) return type;
            }

            return PgCatalogTypes.Text;
        }

        private Scope? Parent => parent;

        private int? TypeIn(string? qualifier, string column)
        {
            if (qualifier is not null)
            {
                return Find(qualifier) is { } source ? source.ColumnType(column) ?? PgCatalogTypes.Text : null;
            }

            return Sources.Select(s => s.ColumnType(column)).FirstOrDefault(static t => t is not null);
        }
    }

    private sealed class Query(List<List<Tok>> items, Scope scope, PgCatalogModel model)
    {
        public Scope Scope => scope;

        public List<(string Name, int Type)> Describe() => [.. items.Where(static i => i.Count > 0).SelectMany(DescribeItem)];

        /// <summary>The columns one select-list item describes: a star its sources' columns, anything else one column.</summary>
        private IEnumerable<(string Name, int Type)> DescribeItem(List<Tok> item)
        {
            if (item.Count == 1 && IsSym(item[0], "*"))
            {
                return scope.Sources.SelectMany(static s => s.Columns);
            }

            if (item.Count == 3 && IsSym(item[1], ".") && IsSym(item[2], "*"))
            {
                return scope.Find(item[0].Text)?.Columns ?? [];
            }

            var (expression, alias) = SplitAlias(item);
            return [(alias ?? ImplicitName(expression), TypeOf(expression, scope, model))];
        }

        private static (List<Tok> Expression, string? Alias) SplitAlias(List<Tok> item)
        {
            if (item.Count >= 3 && IsWord(item[^2], As))
            {
                return (item[..^2], item[^1].Text);
            }

            if (item.Count >= 2 && IsAliasName(item[^1]) && IsAliasable(item[^2]))
            {
                return (item[..^1], item[^1].Text);
            }

            return (item, null);
        }

        private static bool IsAliasable(Tok previous) => previous.Kind switch
        {
            Kind.Word => !NotAliases.Contains(previous.Text),
            Kind.Sym => false,
            _ => true,
        };

        private static string ImplicitName(List<Tok> expression)
        {
            if (expression.Count == 0) return UnnamedColumn;
            var last = expression[^1];
            if (last.Kind is Kind.Word or Kind.Quoted) return last.Text;
            return expression.Count == 2 && expression[0].Kind == Kind.Word && last.Kind == Kind.Group ? expression[0].Text : UnnamedColumn;
        }
    }
}
