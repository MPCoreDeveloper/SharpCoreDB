// <copyright file="TsqlBatchSplitter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text.RegularExpressions;

/// <summary>Splits a T-SQL script on lines that contain only <c>GO</c> (optionally with a repeat count).</summary>
internal static class TsqlBatchSplitter
{
    private enum QuoteState
    {
        None,
        Single,
        Double,
        BlockComment,
    }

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
        QuoteState state = QuoteState.None;

        foreach (string line in lines)
        {
            if (state == QuoteState.None)
            {
                var match = GoLinePattern.Match(line);
                if (match.Success)
                {
                    foundDelimiter = true;
                    AddRepeatedBatch(batches, current, ReadRepeatCount(match));
                    continue;
                }
            }

            ScanLine(line, ref state);
            current.Add(line);
        }

        if (!foundDelimiter)
        {
            batches = [];
            return false;
        }

        AddRepeatedBatch(batches, current, 1);
        return batches.Count > 0;
    }

    private static void AddRepeatedBatch(List<string> batches, List<string> current, int repeat)
    {
        string batch = string.Join("\n", current).Trim();
        current.Clear();
        if (batch.Length == 0)
        {
            return;
        }

        for (int i = 0; i < repeat; i++)
        {
            batches.Add(batch);
        }
    }

    private static int ReadRepeatCount(Match match) => match.Groups["count"].Success
        ? Math.Max(1, int.Parse(match.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture))
        : 1;

    private static void ScanLine(string line, ref QuoteState state)
    {
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (state == QuoteState.Single)
            {
                i = AdvanceSingleQuote(line, i, ref state);
                continue;
            }

            if (state == QuoteState.Double)
            {
                state = c == '"' ? QuoteState.None : QuoteState.Double;
                i++;
                continue;
            }

            if (state == QuoteState.BlockComment)
            {
                bool closed = c == '*' && i + 1 < line.Length && line[i + 1] == '/';
                state = closed ? QuoteState.None : QuoteState.BlockComment;
                i += closed ? 2 : 1;
                continue;
            }

            if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                return;
            }

            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                state = QuoteState.BlockComment;
                i += 2;
                continue;
            }

            if (c == '\'')
            {
                state = QuoteState.Single;
            }
            else if (c == '"')
            {
                state = QuoteState.Double;
            }

            i++;
        }
    }

    private static int AdvanceSingleQuote(string line, int index, ref QuoteState state)
    {
        if (line[index] != '\'')
        {
            return index + 1;
        }

        if (index + 1 < line.Length && line[index + 1] == '\'')
        {
            return index + 2;
        }

        state = QuoteState.None;
        return index + 1;
    }
}
