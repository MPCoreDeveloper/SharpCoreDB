// <copyright file="SqlParser.Postgres.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial: PostgreSQL profile syntax helpers (spec 010 Phase 3). The first slice rewrites the
/// PostgreSQL <c>expr::type</c> cast operator into the ANSI <c>CAST(expr AS type)</c> form the AST executor
/// already evaluates, and is only applied when <see cref="SqlDialectKind.Postgres"/> is active; Native/SQLite
/// keep refusing <c>::</c> with the existing explicit diagnostic.
/// </summary>
public partial class SqlParser
{
    private static readonly Regex PostgresCastPattern = new(
        @"(?<operand>'(?:[^']|'')*'|""(?:[^""]|"")*""|[A-Za-z_][A-Za-z0-9_$]*(?:\.[A-Za-z_][A-Za-z0-9_$]*)?\s*\([^()]*\)|[A-Za-z_][A-Za-z0-9_$]*(?:\.[A-Za-z_][A-Za-z0-9_$]*)?|\([^()]*\)|[0-9]+(?:\.[0-9]+)?)" +
        @"\s*::\s*(?<type>[A-Za-z_][A-Za-z0-9_]*(?:\s+(?:varying|precision|with time zone|without time zone|double precision))?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether this parser runs the PostgreSQL dialect profile.</summary>
    internal bool IsPostgresProfile =>
        DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.Postgres;

    /// <summary>
    /// Applies the PostgreSQL profile statement rewrites in order: dollar-quoted strings, casts, default NULL
    /// ordering and <c>DELETE … USING</c>. Native/SQLite statements are returned unchanged.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The statement as the engine parser reads it.</returns>
    private string PreprocessPostgresSql(string sql)
    {
        if (!IsPostgresProfile)
        {
            return sql;
        }

        sql = RewriteDollarQuotedStrings(sql);
        sql = RewritePostgresCasts(sql);
        sql = RewritePostgresILike(sql);
        sql = RewritePostgresOrderNulls(sql);
        return RewritePostgresDeleteUsing(sql);
    }

    /// <summary>
    /// Rewrites PostgreSQL <c>value::type</c> casts to <c>CAST(value AS type)</c> when the active profile is
    /// PostgreSQL; returns the input unchanged otherwise.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The rewritten statement.</returns>
    private string RewritePostgresCasts(string sql)
    {
        if (!IsPostgresProfile ||
            !sql.Contains("::", StringComparison.Ordinal))
        {
            return sql;
        }

        // Casts can chain (`x::text::int`); rewrite until no operator remains.
        var current = sql;
        for (int pass = 0; pass < 8; pass++)
        {
            var next = PostgresCastPattern.Replace(current, static m =>
                $"CAST({m.Groups["operand"].Value.Trim()} AS {m.Groups["type"].Value.Trim()})");
            if (ReferenceEquals(next, current) || next == current)
            {
                break;
            }

            current = next;
        }

        return current;
    }
}
