// <copyright file="SqlGlobPattern.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;

/// <summary>
/// The single definition of SQL <c>GLOB</c> pattern matching, as SQLite defines it: case-sensitive, <c>*</c> matches
/// any sequence, <c>?</c> one character, and <c>[...]</c> one character of a set, with ranges (<c>[a-z]</c>) and
/// negation (<c>[^0-9]</c>). A <c>]</c> first in a set is a member of it. There is no escape character: <c>[*]</c>
/// matches a literal asterisk.
/// <para>
/// The AST evaluator translated the pattern to a regular expression, so a set kept the regex meaning of characters
/// such as <c>\</c>, and the string path had no GLOB at all.
/// </para>
/// </summary>
internal static class SqlGlobPattern
{
    /// <summary>
    /// Matches <paramref name="value"/> against a GLOB <paramref name="pattern"/>.
    /// </summary>
    /// <param name="value">The value to test.</param>
    /// <param name="pattern">The pattern, without surrounding quotes.</param>
    /// <returns><c>true</c> when the value matches.</returns>
    internal static bool IsMatch(string value, string pattern)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(pattern);

        int v = 0;
        int p = 0;
        int starPattern = -1;
        int starValue = 0;
        while (v < value.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                starPattern = ++p;
                starValue = v;
                continue;
            }

            if (p < pattern.Length && MatchesOne(pattern, ref p, value[v]))
            {
                v++;
                continue;
            }

            if (starPattern < 0)
            {
                return false;
            }

            // Let the last * take one more character and try the rest of the pattern again.
            p = starPattern;
            v = ++starValue;
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>
    /// Whether the pattern element at <paramref name="p"/> (<c>?</c>, a set or a literal) matches <paramref name="c"/>;
    /// on a match <paramref name="p"/> moves past the element.
    /// </summary>
    private static bool MatchesOne(string pattern, ref int p, char c)
    {
        switch (pattern[p])
        {
            case '?':
                p++;
                return true;
            case '[':
                return MatchesSet(pattern, ref p, c);
            default:
                if (pattern[p] != c)
                {
                    return false;
                }

                p++;
                return true;
        }
    }

    /// <summary>
    /// Whether the set that opens at <paramref name="p"/> matches <paramref name="c"/>. A <c>[</c> with no closing
    /// <c>]</c> matches nothing, as in SQLite.
    /// </summary>
    private static bool MatchesSet(string pattern, ref int p, char c)
    {
        int i = p + 1;
        bool negate = i < pattern.Length && pattern[i] == '^';
        if (negate)
        {
            i++;
        }

        bool found = false;
        bool first = true;
        while (i < pattern.Length && (pattern[i] != ']' || first))
        {
            if (i + 2 < pattern.Length && pattern[i + 1] == '-' && pattern[i + 2] != ']')
            {
                found |= c >= pattern[i] && c <= pattern[i + 2];
                i += 3;
            }
            else
            {
                found |= pattern[i] == c;
                i++;
            }

            first = false;
        }

        if (i >= pattern.Length)
        {
            return false;
        }

        p = i + 1;
        return found != negate;
    }
}
