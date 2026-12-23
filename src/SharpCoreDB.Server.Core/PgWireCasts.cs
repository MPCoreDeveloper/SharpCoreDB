// <copyright file="PgWireCasts.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Rewrites PostgreSQL's <c>value::type</c> casts as <c>CAST(value AS type)</c>, which the engine reads. Client tools
/// write <c>::</c> throughout their catalog queries (<c>c.relkind::text</c>, <c>'orders'::regclass</c>,
/// <c>$1::int4</c>), and the engine refused every one. The value is the operand <c>::</c> binds in PostgreSQL: a
/// literal, a parameter, a (qualified) name, a parenthesized expression or a function call. A PostgreSQL type the
/// engine has no affinity for (<c>name</c>, <c>regclass</c>, <c>"char"</c>, an array …) is cast to text, and
/// <c>oid</c> to an integer, which is how the catalog stores them.
/// </summary>
internal static class PgWireCasts
{
    private const string Text = "text";

    private static readonly Dictionary<string, string> EngineTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["name"] = Text, ["\"char\""] = Text, ["bpchar"] = Text, ["regclass"] = Text, ["regtype"] = Text,
        ["regproc"] = Text, ["regprocedure"] = Text, ["regnamespace"] = Text, ["regrole"] = Text, ["regoper"] = Text,
        ["sql_identifier"] = Text, ["character_data"] = Text, ["yes_or_no"] = Text, ["json"] = Text, ["jsonb"] = Text,
        ["uuid"] = Text, ["xml"] = Text, ["inet"] = Text, ["cidr"] = Text, ["pg_node_tree"] = Text,
        ["oid"] = "bigint", ["xid"] = "bigint", ["cardinal_number"] = "integer",
    };

    /// <summary>The types whose name can run on over more words (<c>double precision</c>, <c>character varying</c>).</summary>
    private static readonly HashSet<string> MultiWordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "double", "character", "char", "bit", "time", "timestamp",
    };

    /// <summary>Rewrites every <c>::</c> cast in <paramref name="sql"/> it can read.</summary>
    /// <param name="sql">The statement, as the client sent it.</param>
    /// <returns>The statement with its casts as <c>CAST(… AS …)</c>; the same instance when it has none.</returns>
    public static string Rewrite(string sql)
    {
        if (!sql.Contains("::", StringComparison.Ordinal))
        {
            return sql;
        }

        var current = sql;
        while (TryRewriteFirst(current, out var next))
        {
            current = next;
        }

        return current;
    }

    private static bool TryRewriteFirst(string sql, out string rewritten)
    {
        rewritten = sql;
        var tokens = PgWireSql.Significant(sql);
        for (var i = 1; i + 1 < tokens.Count; i++)
        {
            if (!IsCastOperator(sql, tokens, i))
            {
                continue;
            }

            if (OperandStart(sql, tokens, i - 1) is not { } first || TypeEnd(sql, tokens, i + 2) is not { } last)
            {
                return false;
            }

            var operandStart = tokens[first].Start;
            var operandEnd = tokens[i - 1].Start + tokens[i - 1].Length;
            var typeStart = tokens[i + 2].Start;
            var typeEnd = tokens[last].Start + tokens[last].Length;
            var operand = sql[operandStart..operandEnd];
            var typeName = sql[typeStart..typeEnd];
            rewritten = sql[..operandStart] + (HexBytea(operand, typeName) ?? "CAST(" + operand + " AS " + EngineType(typeName) + ")") + sql[typeEnd..];
            return true;
        }

        return false;
    }

    /// <summary>
    /// PostgreSQL's hex form of a bytea literal (<c>'\x0102ff'::bytea</c>, which DB Deck and pg_dump write) as the blob
    /// literal <c>X'0102ff'</c> the engine reads; null for any other cast. As <c>CAST('\x0102ff' AS bytea)</c> it stored
    /// the bytes of the text instead.
    /// </summary>
    private static string? HexBytea(string operand, string type)
    {
        if (!type.Equals("bytea", StringComparison.OrdinalIgnoreCase) && !type.Equals("pg_catalog.bytea", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (operand.Length < 4 || !operand.StartsWith("'\\x", StringComparison.OrdinalIgnoreCase) || operand[^1] != '\'')
        {
            return null;
        }

        var hex = operand[3..^1];
        return hex.Length % 2 == 0 && hex.All(Uri.IsHexDigit) ? "X'" + hex + "'" : null;
    }

    private static bool IsCastOperator(string sql, List<PgToken> tokens, int i) =>
        IsSymbol(sql, tokens[i], ':') && IsSymbol(sql, tokens[i + 1], ':') &&
        tokens[i].Start + 1 == tokens[i + 1].Start && i + 2 < tokens.Count;

    /// <summary>The index of the first token of the operand that ends at <paramref name="last"/>, or null.</summary>
    private static int? OperandStart(string sql, List<PgToken> tokens, int last)
    {
        var token = tokens[last];
        if (IsSymbol(sql, token, ')'))
        {
            return CallStart(sql, tokens, last);
        }

        if (token.Kind == PgTokenKind.Text)
        {
            return last;
        }

        if (token.Kind == PgTokenKind.Number)
        {
            // $1: the parameter's dollar sign is a symbol of its own.
            return last > 0 && IsSymbol(sql, tokens[last - 1], '$') && tokens[last - 1].Start + 1 == token.Start ? last - 1 : last;
        }

        if (token.Kind is not (PgTokenKind.Word or PgTokenKind.QuotedName))
        {
            return null;
        }

        // A qualified name: a.b, s.t.c.
        var first = last;
        while (first >= 2 && IsSymbol(sql, tokens[first - 1], '.') &&
               tokens[first - 2].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
        {
            first -= 2;
        }

        return first;
    }

    /// <summary>The start of a parenthesized operand, with the function name written against it (<c>f(…)</c>).</summary>
    private static int? CallStart(string sql, List<PgToken> tokens, int close)
    {
        var depth = 0;
        for (var j = close; j >= 0; j--)
        {
            if (IsSymbol(sql, tokens[j], ')'))
            {
                depth++;
            }
            else if (IsSymbol(sql, tokens[j], '(') && --depth == 0)
            {
                var named = j > 0 && tokens[j - 1].Kind is PgTokenKind.Word or PgTokenKind.QuotedName &&
                            tokens[j - 1].Start + tokens[j - 1].Length == tokens[j].Start;
                return named ? OperandStart(sql, tokens, j - 1) : j;
            }
        }

        return null;
    }

    /// <summary>The index of the last token of the type that starts at <paramref name="first"/>, or null.</summary>
    private static int? TypeEnd(string sql, List<PgToken> tokens, int first)
    {
        if (tokens[first].Kind is not (PgTokenKind.Word or PgTokenKind.QuotedName))
        {
            return null;
        }

        var last = first;

        // pg_catalog.int4, information_schema.sql_identifier.
        while (last + 2 < tokens.Count && IsSymbol(sql, tokens[last + 1], '.') &&
               tokens[last + 2].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
        {
            last += 2;
        }

        if (MultiWordTypes.Contains(tokens[last].Text(sql)))
        {
            last = MultiWordEnd(sql, tokens, last);
        }

        last = ModifierEnd(sql, tokens, last);

        // An array type: text[], int2[].
        while (last + 2 < tokens.Count && IsSymbol(sql, tokens[last + 1], '[') && IsSymbol(sql, tokens[last + 2], ']'))
        {
            last += 2;
        }

        return last;
    }

    /// <summary>The end of double precision, character varying, timestamp(3) with time zone and the like.</summary>
    private static int MultiWordEnd(string sql, List<PgToken> tokens, int last)
    {
        last = ModifierEnd(sql, tokens, last);
        if (last + 1 < tokens.Count && (tokens[last + 1].Is(sql, "precision") || tokens[last + 1].Is(sql, "varying")))
        {
            return last + 1;
        }

        var zone = last + 1 < tokens.Count && (tokens[last + 1].Is(sql, "with") || tokens[last + 1].Is(sql, "without"));
        return zone && last + 3 < tokens.Count && tokens[last + 2].Is(sql, "time") && tokens[last + 3].Is(sql, "zone")
            ? last + 3
            : last;
    }

    /// <summary>The end of a type modifier written after the type: varchar(20), numeric(10, 2).</summary>
    private static int ModifierEnd(string sql, List<PgToken> tokens, int last)
    {
        if (last + 1 >= tokens.Count || !IsSymbol(sql, tokens[last + 1], '('))
        {
            return last;
        }

        for (var j = last + 2; j < tokens.Count; j++)
        {
            if (IsSymbol(sql, tokens[j], ')'))
            {
                return j;
            }

            if (tokens[j].Kind != PgTokenKind.Number && !IsSymbol(sql, tokens[j], ','))
            {
                return last;
            }
        }

        return last;
    }

    /// <summary>The engine's name for a PostgreSQL type: arrays and the types it has no affinity for become text.</summary>
    private static string EngineType(string type)
    {
        var compact = string.Join(' ', type.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (compact.EndsWith(']'))
        {
            return Text;
        }

        var bare = compact[(compact.LastIndexOf('.') + 1)..];
        return EngineTypes.TryGetValue(bare, out var engine) ? engine : bare;
    }

    private static bool IsSymbol(string sql, PgToken token, char symbol) =>
        token.Kind == PgTokenKind.Symbol && sql[token.Start] == symbol;
}
