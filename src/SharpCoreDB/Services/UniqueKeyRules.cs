// <copyright file="UniqueKeyRules.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Globalization;
using System.Text;

/// <summary>
/// The one definition of a UNIQUE key's canonical form and duplicate check shared by the directory and single-file
/// layouts (epic #989, step 2). A key column is canonicalised under its declared collation, lengths are prefixed so
/// <c>("ab", "c")</c> and <c>("a", "bc")</c> stay distinct, and a NULL in any key column produces no key (SQLite
/// treats NULLs as distinct).
/// </summary>
internal static class UniqueKeyRules
{
    /// <summary>Canonical text form of one key column value under its collation.</summary>
    internal static string CanonicalPart(object? value, CollationType collation)
    {
        var text = value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return collation switch
        {
            CollationType.NoCase or CollationType.UnicodeCaseInsensitive => text.ToUpperInvariant(),
            CollationType.RTrim => text.TrimEnd(),
            _ => text,
        };
    }

    /// <summary>
    /// Builds the length-prefixed tuple key, or <see langword="null"/> when any value is NULL (or the key has no
    /// columns).
    /// </summary>
    internal static string? CompositeKey(IReadOnlyList<object?> values, IReadOnlyList<CollationType> collations)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var key = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (value is null or DBNull)
            {
                return null;
            }

            var text = CanonicalPart(value, i < collations.Count ? collations[i] : CollationType.Binary);
            key.Append(text.Length).Append(':').Append(text);
        }

        return key.ToString();
    }

    /// <summary>
    /// Refuses the rows that repeat a key in <paramref name="columns"/> (optionally limited to rows <paramref name="covers"/>
    /// selects for a filtered index). <paramref name="throwDuplicate"/> supplies the caller's SQLite-shaped message.
    /// </summary>
    internal static void VerifyRowsUnique(
        IEnumerable<Dictionary<string, object>> rows,
        IReadOnlyList<string> columns,
        IReadOnlyList<CollationType> collations,
        Func<Dictionary<string, object>, bool>? covers,
        Action<IReadOnlyList<string>, IReadOnlyList<object?>> throwDuplicate)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new object?[columns.Count];
        foreach (var row in rows)
        {
            if (covers is not null && !covers(row))
            {
                continue;
            }

            for (int i = 0; i < columns.Count; i++)
            {
                values[i] = row.TryGetValue(columns[i], out var value) ? value : null;
            }

            var key = CompositeKey(values, collations);
            if (key is not null && !seen.Add(key))
            {
                throwDuplicate(columns, values);
            }
        }
    }
}
