// <copyright file="TsqlBatchSplitter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>
/// Splits a T-SQL script on lines that contain only <c>GO</c> (optionally followed by a repeat count), the
/// batch separator SQL Server tools emit. Lines inside string literals or block comments are never delimiters.
/// </summary>
internal static class TsqlBatchSplitter
{
    private static readonly Regex GoLinePattern = new(
        @"^\s*GO(?:\s+(?<count>\d+))?\s*(?:--.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Splits <paramref name="sql"/> into batches when it contains at least one GO line.</summary>
    internal static bool TrySplit(string sql, out List<string> batches)
    {
        batches = [];
        string[] lines = sql.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var current = new List<string>();
        bool foundDelimiter = false;
        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        bool inBlockComment = false;

        foreach (string line in lines)
        {
            if (!inSingleQuote && !inDoubleQuote && !inBlockComment)
            {
                var match = GoLinePattern.Match(line);
                if (match.Success)
                {
                    foundDelimiter = true;
                    int repeat = match.Groups["count"].Success
                        ? Math.Max(1, int.Parse(match.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture))
                        : 1;
                    for (int i = 0; i < repeat; i++)
                    {
                        string batch = string.Join("\n", current).Trim();
                        if (batch.Length > 0)
                        {
                            batches.Add(batch);
                        }
                    }

                    current.Clear();
                    continue;
                }
            }

            TrackTsqlQuoteState(line, ref inSingleQuote, ref inDoubleQuote, ref inBlockComment);
            current.Add(line);
        }

        if (!foundDelimiter)
        {
            batches = [];
            return false;
        }

        string trailing = string.Join("\n", current).Trim();
        if (trailing.Length > 0)
        {
            batches.Add(trailing);
        }

        return batches.Count > 0;
    }

    private static void TrackTsqlQuoteState(string line, ref bool inSingleQuote, ref bool inDoubleQuote, ref bool inBlockComment)
    {
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                break;
            }

            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
            }
        }
    }
}
