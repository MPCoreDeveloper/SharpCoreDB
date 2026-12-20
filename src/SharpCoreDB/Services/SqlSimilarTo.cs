// <copyright file="SqlSimilarTo.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// ANSI SQL <c>SIMILAR TO</c>: the whole value must match the pattern. SQL wildcards <c>%</c> (any sequence) and
/// <c>_</c> (one character) are translated, regex atoms such as <c>.</c>, <c>[...]</c>, <c>*</c>, <c>+</c>, <c>|</c>
/// and <c>()</c> keep their meaning, and the pattern is anchored with <c>^…$</c>.
/// </summary>
internal static class SqlSimilarTo
{
    /// <summary>Whether <paramref name="value"/> matches <paramref name="pattern"/> as a SIMILAR TO predicate.</summary>
    /// <param name="value">The value as text.</param>
    /// <param name="pattern">The SQL SIMILAR TO pattern.</param>
    /// <returns><see langword="true"/> when the whole value matches.</returns>
    public static bool IsMatch(string value, string pattern)
    {
        var regex = ToRegex(pattern);
        try
        {
            return Regex.IsMatch(value, regex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"invalid SIMILAR TO pattern: {pattern}", ex);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Translates a SQL SIMILAR TO pattern into an anchored .NET regular expression.</summary>
    /// <param name="pattern">The SQL pattern.</param>
    /// <returns>The anchored regular expression.</returns>
    internal static string ToRegex(string pattern)
    {
        var builder = new StringBuilder(pattern.Length + 4);
        builder.Append('^');
        bool inClass = false;
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (inClass)
            {
                builder.Append(c);
                if (c == ']')
                {
                    inClass = false;
                }

                i++;
                continue;
            }

            switch (c)
            {
                case '%':
                    builder.Append(".*");
                    break;
                case '_':
                    builder.Append('.');
                    break;
                case '[':
                    inClass = true;
                    builder.Append('[');
                    break;
                case '\\' when i + 1 < pattern.Length:
                    i++;
                    builder.Append(Regex.Escape(pattern[i].ToString()));
                    break;
                default:
                    builder.Append(c);
                    break;
            }

            i++;
        }

        if (inClass)
        {
            builder.Append(']');
        }

        builder.Append('$');
        return builder.ToString();
    }
}
