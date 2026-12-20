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

            int start = i;
            if (span[i] is '"' or '\'' or '`' or '[')
            {
                char closing = span[i] == '[' ? ']' : span[i];
                i++;
                while (i < span.Length && span[i] != closing)
                {
                    i++;
                }

                if (i < span.Length)
                {
                    i++;
                }

                tokens.Add(span[start..i].ToString());
                continue;
            }

            while (i < span.Length && !IsSeparator(span[i], splitOnCommas))
            {
                i++;
            }

            tokens.Add(span[start..i].ToString());
        }

        return tokens;
    }

    private static bool IsSeparator(char c, bool splitOnCommas) =>
        char.IsWhiteSpace(c) || c == ';' || (splitOnCommas && c == ',');
}
