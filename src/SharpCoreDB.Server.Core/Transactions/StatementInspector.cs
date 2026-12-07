// <copyright file="StatementInspector.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Globalization;
using System.Linq;

namespace SharpCoreDB.Server.Core.Transactions;

/// <summary>A single-row INSERT parsed into table + columns (optional) + values (issue #613).</summary>
/// <param name="Table">The target table.</param>
/// <param name="Columns">The explicit column list, or <c>null</c> when the statement omits it.</param>
/// <param name="Values">The row values, resolved from literals and bound parameters.</param>
internal sealed record ParsedInsert(string Table, IReadOnlyList<string>? Columns, IReadOnlyList<object?> Values);

/// <summary>
/// Minimal SQL shape inspection for the read-through overlay (issue #613). It recognises exactly what the overlay can
/// answer safely — a single-row <c>INSERT</c> and a simple <c>SELECT [*|cols] FROM t [WHERE ...]</c> — and returns
/// <c>false</c> for everything else so the caller can fall back to materialising the buffer.
/// </summary>
internal static class StatementInspector
{
    private static readonly string[] UnsupportedSelectClauses =
    [
        " JOIN ", " ORDER ", " LIMIT ", " GROUP ", " HAVING ", " UNION ", " DISTINCT ", " OFFSET ",
    ];

    /// <summary>Parses a single-row <c>INSERT INTO t [(cols)] VALUES (vals)</c>.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="parameters">Bound parameters.</param>
    /// <param name="parsed">The parsed INSERT when the method returns <c>true</c>.</param>
    /// <returns><c>true</c> when the statement is a single-row INSERT this overlay can reproduce.</returns>
    public static bool TryParseSingleRowInsert(string sql, Dictionary<string, object?> parameters, out ParsedInsert parsed) // NOSONAR:S3776 - single-row INSERT shape parser; splitting the token walk would obscure it
    {
        parsed = null!;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var s = sql.Trim();
        var upper = s.ToUpperInvariant();
        if (!upper.StartsWith("INSERT", StringComparison.Ordinal))
        {
            return false;
        }

        var intoIdx = upper.IndexOf("INTO", StringComparison.Ordinal);
        if (intoIdx < 0)
        {
            return false;
        }

        var afterInto = s[(intoIdx + 4)..].TrimStart();
        var i = 0;
        while (i < afterInto.Length && !char.IsWhiteSpace(afterInto[i]) && afterInto[i] != '(')
        {
            i++;
        }

        var table = Unquote(afterInto[..i].Trim());
        if (table.Length == 0)
        {
            return false;
        }

        var rest = afterInto[i..].TrimStart();
        IReadOnlyList<string>? columns = null;
        if (rest.StartsWith('('))
        {
            var close = FindMatchingParen(rest, 0);
            if (close < 0)
            {
                return false;
            }

            var cols = new List<string>();
            foreach (var raw in SplitTopLevel(rest[1..close], ','))
            {
                var name = Unquote(raw.Trim());
                if (name.Length > 0)
                {
                    cols.Add(name);
                }
            }

            columns = cols;
            rest = rest[(close + 1)..].TrimStart();
        }

        if (!rest.ToUpperInvariant().StartsWith("VALUES", StringComparison.Ordinal))
        {
            return false;
        }

        rest = rest[6..].TrimStart();
        if (!rest.StartsWith('('))
        {
            return false;
        }

        var vClose = FindMatchingParen(rest, 0);
        if (vClose < 0)
        {
            return false;
        }

        var values = new List<object?>();
        foreach (var raw in SplitTopLevel(rest[1..vClose], ','))
        {
            values.Add(ResolveValue(raw, parameters));
        }

        if (columns is not null && columns.Count != values.Count)
        {
            return false;
        }

        parsed = new ParsedInsert(table, columns, values);
        return true;
    }

    /// <summary>
    /// Parses a simple <c>SELECT [*|cols] FROM t [WHERE ...]</c>. Returns <c>false</c> when the query carries a clause
    /// the overlay cannot reproduce (JOIN/ORDER BY/LIMIT/GROUP BY/UNION/DISTINCT/OFFSET).
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="table">The single source table.</param>
    /// <param name="where">The WHERE clause, or <c>null</c>.</param>
    /// <param name="columns">The explicit projection, or <c>null</c> for <c>*</c>.</param>
    /// <returns><c>true</c> when the SELECT is a shape the overlay can answer.</returns>
    public static bool TryParseSimpleSelect(string sql, out string table, out string? where, out IReadOnlyList<string>? columns) // NOSONAR:S3776 - simple SELECT shape parser
    {
        table = string.Empty;
        where = null;
        columns = null;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var s = sql.Trim();
        var upper = s.ToUpperInvariant();
        if (!upper.StartsWith("SELECT", StringComparison.Ordinal))
        {
            return false;
        }

        if (UnsupportedSelectClauses.Any(clause => upper.Contains(clause, StringComparison.Ordinal)))
        {
            return false;
        }

        var fromIdx = upper.IndexOf(" FROM ", StringComparison.Ordinal);
        if (fromIdx < 0)
        {
            return false;
        }

        var selectList = s[6..fromIdx].Trim();
        var afterFrom = s[(fromIdx + 6)..].TrimStart();
        var j = 0;
        while (j < afterFrom.Length && !char.IsWhiteSpace(afterFrom[j]) && afterFrom[j] != ';')
        {
            j++;
        }

        table = Unquote(afterFrom[..j].Trim());
        if (table.Length == 0)
        {
            return false;
        }

        var remainder = afterFrom[j..].Trim().TrimEnd(';').Trim();
        if (remainder.Length > 0)
        {
            if (!remainder.ToUpperInvariant().StartsWith("WHERE", StringComparison.Ordinal))
            {
                return false;
            }

            where = remainder[5..].Trim();
            if (where.Length == 0)
            {
                where = null;
            }
        }

        if (selectList != "*")
        {
            var cols = new List<string>();
            foreach (var raw in SplitTopLevel(selectList, ','))
            {
                var name = Unquote(raw.Trim());
                if (name.Length > 0)
                {
                    cols.Add(name);
                }
            }

            if (cols.Count == 0)
            {
                return false;
            }

            columns = cols;
        }

        return true;
    }

    private static int FindMatchingParen(string s, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < s.Length; i++)
        {
            if (s[i] == '(')
            {
                depth++;
            }
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static List<string> SplitTopLevel(string s, char separator) // NOSONAR:S3776 - quote/paren aware splitter
    {
        var parts = new List<string>();
        var depth = 0;
        var inQuote = false;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (inQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'')
                    {
                        i++; // NOSONAR:S127 - skip the doubled quote's second character by design
                        continue;
                    }

                    inQuote = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inQuote = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == separator && depth == 0)
            {
                parts.Add(s[start..i]);
                start = i + 1;
            }
        }

        parts.Add(s[start..]);
        return parts;
    }

    private static object? ResolveValue(string raw, Dictionary<string, object?> parameters)
    {
        var t = raw.Trim();
        if (t.Length == 0)
        {
            return null;
        }

        if (t[0] == '@')
        {
            if (parameters.TryGetValue(t, out var withAt))
            {
                return withAt;
            }

            if (parameters.TryGetValue(t[1..], out var withoutAt))
            {
                return withoutAt;
            }

            return null;
        }

        if (t.Length >= 2 && t[0] == '\'' && t[^1] == '\'')
        {
            return t[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (t.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return DBNull.Value;
        }

        if (t.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (t.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return t;
    }

    private static string Unquote(string token)
    {
        if (token.Length >= 2)
        {
            var a = token[0];
            var b = token[^1];
            if ((a == '"' && b == '"') || (a == '`' && b == '`') || (a == '[' && b == ']'))
            {
                return token[1..^1];
            }
        }

        return token;
    }
}
