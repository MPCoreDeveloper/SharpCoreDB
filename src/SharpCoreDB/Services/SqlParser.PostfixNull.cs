// <copyright file="SqlParser.PostfixNull.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System.Text;

/// <summary>
/// SqlParser partial: SQLite's postfix NULL tests. <c>x ISNULL</c> is <c>x IS NULL</c>, and <c>x NOTNULL</c> and
/// <c>x NOT NULL</c> are <c>x IS NOT NULL</c>. The statement readers know only the IS forms: without this,
/// <c>SELECT a ISNULL FROM t</c> read ISNULL as an alias of <c>a</c> and answered the column's values, and a WHERE
/// that tested <c>a NOTNULL</c> was refused.
/// </summary>
public partial class SqlParser
{
    /// <summary>Writes the postfix NULL tests of a query or data statement in their IS form, and splits it again.</summary>
    private static void RewritePostfixNullTests(ref string sql, ref string[] parts)
    {
        if (parts.Length == 0 || !ReadsOrWritesRows(parts[0]) || !sql.Contains("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var rewritten = RewritePostfixNullTests(sql);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>Whether a statement that starts with <paramref name="word"/> reads or writes rows (no DDL).</summary>
    private static bool ReadsOrWritesRows(string word) =>
        word.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase) ||
        word.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("INSERT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("DELETE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rewrites <c>x ISNULL</c> as <c>x IS NULL</c>, and <c>x NOTNULL</c> and <c>x NOT NULL</c> as <c>x IS NOT NULL</c>,
    /// wherever the word follows a complete expression. Quoted names, function calls and <c>IS NOT NULL</c> are kept.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The statement, rewritten, or <paramref name="sql"/> itself when it has no postfix NULL test.</returns>
    internal static string RewritePostfixNullTests(string sql)
    {
        StringBuilder? rewritten = null;
        int copied = 0;
        IdentifierToken? previous = null;
        foreach (var token in IdentifierTokens(sql))
        {
            if (PostfixNullTest(sql, token, previous) is { } test)
            {
                rewritten ??= new StringBuilder(sql.Length + 16);
                rewritten.Append(sql, copied, test.Start - copied).Append(test.Text);
                copied = token.End;
            }

            previous = token;
        }

        return rewritten is null ? sql : rewritten.Append(sql, copied, sql.Length - copied).ToString();
    }

    /// <summary>
    /// The IS form of the postfix NULL test that ends at <paramref name="token"/>, and where the test's words start;
    /// <see langword="null"/> when the token ends none.
    /// </summary>
    private static (int Start, string Text)? PostfixNullTest(string sql, IdentifierToken token, IdentifierToken? previous)
    {
        int after = NextSignificant(sql, token.End);
        if (token.Quote != '\0' || (after < sql.Length && sql[after] is '(' or '.'))
        {
            return null;
        }

        var word = sql.AsSpan(token.Start, token.End - token.Start);
        if (word.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) || word.Equals("NOTNULL", StringComparison.OrdinalIgnoreCase))
        {
            if (!EndsExpression(sql, 0, token.Start))
            {
                return null;
            }

            var test = word[0] is 'I' or 'i' ? "IS NULL" : "IS NOT NULL";
            return (token.Start, test);
        }

        return word.Equals("NULL", StringComparison.OrdinalIgnoreCase) &&
               previous is { Quote: '\0' } not &&
               sql.AsSpan(not.Start, not.End - not.Start).Equals("NOT", StringComparison.OrdinalIgnoreCase) &&
               PreviousSignificant(sql, token.Start) == not.End - 1 &&
               EndsExpression(sql, 0, not.Start)
            ? (not.Start, "IS NOT NULL")
            : null;
    }
}
