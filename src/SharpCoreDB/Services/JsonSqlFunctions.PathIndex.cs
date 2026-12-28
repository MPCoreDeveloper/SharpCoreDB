// <copyright file="JsonSqlFunctions.PathIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>
/// The JSON-path half of the SQL/JSON tier-4 work (issue #957): what a <c>CREATE JSON INDEX … FOR ('$.path')</c>
/// statement means and what a JSON path predicate extracts, read through the one path parser of tier 0
/// (<see cref="ParsePath"/>).
/// <para>
/// An index is keyed by the <em>canonical</em> form of its path, so <c>'$.a.b'</c> and <c>'$."a"."b"'</c> are the same
/// path — the statement and the query need not spell it the same way.
/// </para>
/// </summary>
internal static partial class JsonSqlFunctions
{
    /// <summary>
    /// The canonical text of a JSON path — one spelling per path, so two spellings of the same path meet.
    /// </summary>
    /// <param name="path">The path text as written.</param>
    /// <returns>The canonical path.</returns>
    /// <exception cref="InvalidOperationException">The text is not a JSON path.</exception>
    internal static string CanonicalizePath(string path)
    {
        var steps = ParsePath(path);
        var builder = new StringBuilder("$");
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case PathStepKind.Member:
                    if (IsBareLabel(step.Name))
                    {
                        builder.Append('.').Append(step.Name);
                    }
                    else
                    {
                        builder.Append(".\"").Append(step.Name.Replace("\\", "\\\\", StringComparison.Ordinal)
                            .Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
                    }

                    break;

                case PathStepKind.Index:
                    builder.Append('[').Append(step.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
                    break;

                case PathStepKind.FromEnd:
                    builder.Append("[#-").Append(step.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
                    break;

                case PathStepKind.Count:
                    builder.Append("[#]");
                    break;

                default:
                    builder.Append("[*]");
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>Whether a member label can be written bare (<c>.name</c>) rather than quoted (<c>."name"</c>).</summary>
    /// <param name="name">The label.</param>
    /// <returns><see langword="true"/> for letters, digits and underscores.</returns>
    private static bool IsBareLabel(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a path selects at most one element, which is what a JSON path index can key a row by: a wildcard
    /// (<c>.*</c>, <c>[*]</c>) and the array count (<c>[#]</c>) select several elements or a number instead.
    /// </summary>
    /// <param name="path">The path text.</param>
    /// <returns><see langword="true"/> when the path names one element.</returns>
    /// <exception cref="InvalidOperationException">The text is not a JSON path.</exception>
    internal static bool IsSingleValuedPath(string path)
    {
        foreach (var step in ParsePath(path))
        {
            if (step.Kind is PathStepKind.Wildcard or PathStepKind.Count)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a text is well-formed JSON, the tier-0 model's own test (<c>json_valid</c>).
    /// </summary>
    /// <param name="text">The text to test.</param>
    /// <returns><see langword="true"/> when the text parses as JSON.</returns>
    internal static bool IsWellFormedJson(string text) => TryParse(text);

    /// <summary>
    /// The SQL value <c>json_extract(document, path)</c> answers for one path — the value a JSON path index stores for
    /// a row. A path that selects nothing, and a document that is not well-formed JSON, answer
    /// <see langword="null"/> with <paramref name="malformed"/> telling the two apart.
    /// </summary>
    /// <param name="document">The column value.</param>
    /// <param name="steps">The parsed path.</param>
    /// <param name="value">The extracted SQL value.</param>
    /// <param name="malformed">Whether the document is not well-formed JSON.</param>
    /// <returns><see langword="true"/> when the path selected exactly one element.</returns>
    internal static bool TryExtractIndexValue(
        object? document, List<PathStep> steps, out object? value, out bool malformed)
    {
        value = null;
        malformed = false;
        if (document is null or DBNull)
        {
            return false;
        }

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(Text(document));
        }
        catch (System.Text.Json.JsonException)
        {
            malformed = true;
            return false;
        }

        using (parsed)
        {
            var current = new List<JsonSelection> { JsonSelection.Of(parsed.RootElement) };
            foreach (var step in steps)
            {
                var next = new List<JsonSelection>();
                foreach (var selection in current)
                {
                    Advance(selection, step, next);
                }

                current = next;
                if (current.Count == 0)
                {
                    return false;
                }
            }

            if (current.Count != 1)
            {
                return false;
            }

            value = ToSqlValue(current[0]);
            return value is not null;
        }
    }
}
