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
    /// <summary>One resolved unique-key definition: its columns, their collations and an optional filter predicate.</summary>
    internal sealed class UniqueKeySpec(
        IReadOnlyList<string> columns,
        IReadOnlyList<CollationType> collations,
        string? filter = null)
    {
        internal IReadOnlyList<string> Columns { get; } = columns;

        internal IReadOnlyList<CollationType> Collations { get; } = collations;

        internal string? Filter { get; } = string.IsNullOrWhiteSpace(filter) ? null : filter;

        internal string? KeyOf(IReadOnlyDictionary<string, object> row)
        {
            var values = new object?[this.Columns.Count];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = row.TryGetValue(this.Columns[i], out var value) ? value : null;
            }

            return CompositeKey(values, this.Collations);
        }

        internal bool Covers(Func<string, Dictionary<string, object>, bool>? matchesFilter, Dictionary<string, object> row) =>
            this.Filter is null || (matchesFilter is not null && matchesFilter(this.Filter, row));
    }

    /// <summary>One row transition validated by an UPDATE: the row before and after, and the columns the statement set.</summary>
    internal sealed class UniqueKeyTransition(
        Dictionary<string, object> originalRow,
        Dictionary<string, object> finalRow,
        IReadOnlySet<string>? changedColumns)
    {
        internal Dictionary<string, object> OriginalRow { get; } = originalRow;

        internal Dictionary<string, object> FinalRow { get; } = finalRow;

        internal IReadOnlySet<string>? ChangedColumns { get; } = changedColumns;
    }

    /// <summary>
    /// Validates one INSERT row against every key definition. The shared algorithm computes the canonical key and
    /// asks the layout's <paramref name="keyExists"/> whether a stored row already holds it.
    /// </summary>
    internal static void ValidateInsert(
        IReadOnlyList<UniqueKeySpec> specs,
        Dictionary<string, object> row,
        Func<string, Dictionary<string, object>, bool>? matchesFilter,
        Func<UniqueKeySpec, string, Dictionary<string, object>, bool> keyExists,
        Action<UniqueKeySpec, Dictionary<string, object>> throwDuplicate)
    {
        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (!spec.Covers(matchesFilter, row))
            {
                continue;
            }

            if (spec.KeyOf(row) is { } key && keyExists(spec, key, row))
            {
                throwDuplicate(spec, row);
            }
        }
    }

    /// <summary>
    /// Validates an INSERT batch against stored rows and against duplicates inside the same statement before any row
    /// is written. Shared by both layouts.
    /// </summary>
    internal static void ValidateInsertBatch(
        IReadOnlyList<UniqueKeySpec> specs,
        IReadOnlyList<Dictionary<string, object>> rows,
        Func<string, Dictionary<string, object>, bool>? matchesFilter,
        Func<UniqueKeySpec, string, Dictionary<string, object>, bool> keyExists,
        Action<UniqueKeySpec, Dictionary<string, object>> throwDuplicate)
    {
        for (int s = 0; s < specs.Count; s++)
        {
            var spec = specs[s];
            HashSet<string>? added = null;
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                if (!spec.Covers(matchesFilter, row))
                {
                    continue;
                }

                if (spec.KeyOf(row) is not { } key)
                {
                    continue;
                }

                if (keyExists(spec, key, row) || !(added ??= new HashSet<string>(StringComparer.Ordinal)).Add(key))
                {
                    throwDuplicate(spec, row);
                }
            }
        }
    }

    /// <summary>
    /// Validates an UPDATE's row transitions statement-atomically: keys the matched rows free are released first, then
    /// each final row claims its key. A duplicate inside the statement, or a key held by an untouched row, is refused
    /// before any row is written. Shared by both layouts.
    /// </summary>
    internal static void ValidateUpdate(
        IReadOnlyList<UniqueKeySpec> specs,
        IReadOnlyList<UniqueKeyTransition> transitions,
        Func<string, Dictionary<string, object>, bool>? matchesFilter,
        Func<UniqueKeySpec, string, Dictionary<string, object>, bool> keyExists,
        Action<UniqueKeySpec, Dictionary<string, object>> throwDuplicate)
    {
        if (transitions.Count == 0)
        {
            return;
        }

        for (int s = 0; s < specs.Count; s++)
        {
            var spec = specs[s];
            var relevant = new List<UniqueKeyTransition>(transitions.Count);
            var released = new HashSet<string>(StringComparer.Ordinal);
            for (int t = 0; t < transitions.Count; t++)
            {
                var transition = transitions[t];
                if (spec.Filter is null &&
                    transition.ChangedColumns is { } changed &&
                    !TouchesAny(spec.Columns, changed))
                {
                    continue;
                }

                relevant.Add(transition);
                if (spec.Covers(matchesFilter, transition.OriginalRow) &&
                    spec.KeyOf(transition.OriginalRow) is { } oldKey)
                {
                    released.Add(oldKey);
                }
            }

            if (relevant.Count == 0)
            {
                continue;
            }

            var claimed = new HashSet<string>(StringComparer.Ordinal);
            for (int t = 0; t < relevant.Count; t++)
            {
                var transition = relevant[t];
                if (!spec.Covers(matchesFilter, transition.FinalRow) ||
                    spec.KeyOf(transition.FinalRow) is not { } newKey)
                {
                    continue;
                }

                if (!claimed.Add(newKey))
                {
                    throwDuplicate(spec, transition.FinalRow);
                    continue;
                }

                bool originalCovered = spec.Covers(matchesFilter, transition.OriginalRow);
                var oldKey = originalCovered ? spec.KeyOf(transition.OriginalRow) : null;
                if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
                {
                    continue; // the row keeps its own key
                }

                if (keyExists(spec, newKey, transition.FinalRow) && !released.Contains(newKey))
                {
                    throwDuplicate(spec, transition.FinalRow);
                }
            }
        }
    }

    private static bool TouchesAny(IReadOnlyList<string> columns, IReadOnlySet<string> changed)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (changed.Contains(columns[i]))
            {
                return true;
            }
        }

        return false;
    }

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
