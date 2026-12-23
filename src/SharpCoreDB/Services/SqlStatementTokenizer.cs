// <copyright file="SqlStatementTokenizer.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Collections.Generic;

/// <summary>
/// Splits a statement into whitespace-separated tokens, keeping a quoted name in one token — shared by the
/// transaction-statement reader (<see cref="SqlTransactionStatement"/>) and the sequence DDL reader
/// (<see cref="SqlParser"/>.Sequences) instead of each keeping its own copy.
/// </summary>
internal static class SqlStatementTokenizer
{
    /// <summary>Splits <paramref name="sql"/> into tokens.</summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="splitOnCommas">When true a comma also separates tokens (option lists such as <c>SET TRANSACTION …</c>).</param>
    /// <returns>The tokens, in order.</returns>
    internal static List<string> Tokenize(string sql, bool splitOnCommas = false)
    {
        var tokens = new List<string>();
        var span = sql.AsSpan().Trim();
        int i = 0;

        while (i < span.Length)
        {
            while (i < span.Length && IsSeparator(span[i], splitOnCommas))
            {
                i++;
            }

            if (i >= span.Length)
            {
                break;
            }

            // A quoted part may start the token or follow a dot inside it ("sales"."order seq", sales."Odd Seq"), and a
            // separator inside the quotes does not end the token (issue #874: a quoted part of a qualified name was cut
            // at its first space).
            int start = i;
            do
            {
                i = span[i] is '"' or '`' or '[' || (i == start && span[i] == '\'') ? SkipQuoted(span, i) : i + 1;
            }
            while (i < span.Length && !IsSeparator(span[i], splitOnCommas));

            tokens.Add(span[start..i].ToString());
        }

        return tokens;
    }

    /// <summary>Returns the index after the quote that closes the one at <paramref name="open"/>, or the length.</summary>
    private static int SkipQuoted(ReadOnlySpan<char> span, int open)
    {
        char closing = span[open] == '[' ? ']' : span[open];
        int close = span[(open + 1)..].IndexOf(closing);
        return close < 0 ? span.Length : open + close + 2;
    }

    private static bool IsSeparator(char c, bool splitOnCommas) =>
        char.IsWhiteSpace(c) || c == ';' || (splitOnCommas && c == ',');
}
