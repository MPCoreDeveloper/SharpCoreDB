// <copyright file="SqlParser.DoubledQuoteNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Text;

/// <summary>
/// SqlParser partial: a quoted name holding its own quote character — <c>"a""b"</c> or <c>`a``b`</c>, the name
/// <c>a"b</c> / <c>a`b</c>. CREATE TABLE stores such a name correctly, but the row paths read a quoted name by trimming
/// its quote characters (<c>Trim('"', '[', ']', '`')</c>), which leaves the doubled quote in place: SELECT answered
/// NULL, WHERE matched nothing, INSERT with a column list failed with an index error and UPDATE refused the column. The
/// name is rewritten once, before the statement runs, to its bracketed form <c>[a"b]</c>, which every one of those paths
/// already reads, since a bracketed name has no escape to undo.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Rewrites each double-quoted or backticked name that holds a doubled quote and names a table or a column of the
    /// database to its bracketed form. A name that names nothing is left as written, so SQLite's reading of a
    /// double-quoted word that is no column as a string literal still applies; a name holding <c>]</c> has no bracketed
    /// form and is left too.
    /// </summary>
    /// <param name="sql">The statement, rewritten in place.</param>
    /// <param name="parts">The statement's tokens, re-split when the statement changes.</param>
    private void RewriteDoubledQuoteNames(ref string sql, ref string[] parts)
    {
        if (parts.Length == 0 || !ReadsOrWritesRows(parts[0]) ||
            (!sql.Contains("\"\"", StringComparison.Ordinal) && !sql.Contains("``", StringComparison.Ordinal)))
        {
            return;
        }

        var rewritten = RewriteDoubledQuoteNames(sql);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    private string RewriteDoubledQuoteNames(string sql)
    {
        StringBuilder? builder = null;
        int copied = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '[')
            {
                i = SkipQuoted(sql, i, c == '[' ? ']' : c);
                continue;
            }

            if (c is not ('"' or '`'))
            {
                i++;
                continue;
            }

            int end = SkipQuoted(sql, i, c);
            var inner = sql[(i + 1)..Math.Max(i + 1, end - 1)];
            var doubled = new string(c, 2);
            if (inner.Contains(doubled, StringComparison.Ordinal))
            {
                var name = inner.Replace(doubled, c.ToString(), StringComparison.Ordinal);
                if (!name.Contains(']') && NamesTableOrColumn(name))
                {
                    builder ??= new StringBuilder(sql.Length);
                    builder.Append(sql, copied, i - copied).Append('[').Append(name).Append(']');
                    copied = end;
                }
            }

            i = end;
        }

        return builder is null ? sql : builder.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>Whether a name token holds a doubled quote character (<c>"a""b"</c>, <c>`a``b`</c>).</summary>
    private static bool HasDoubledQuote(string? name) =>
        name is not null &&
        (name.Contains("\"\"", StringComparison.Ordinal) || name.Contains("``", StringComparison.Ordinal));

    private bool NamesTableOrColumn(string name)
    {
        foreach (var (tableName, table) in this.tables)
        {
            if (tableName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                table.Columns.Any(column => column.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}
