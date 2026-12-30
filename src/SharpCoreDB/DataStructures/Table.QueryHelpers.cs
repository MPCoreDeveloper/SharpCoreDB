// <copyright file="Table.QueryHelpers.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Services;

/// <summary>
/// Query helper methods for Table - WHERE clause parsing, row deserialization, result ordering.
/// These are core methods used by SELECT operations across all storage modes.
/// </summary>
public partial class Table
{
    /// <summary>
    /// Tries to parse a simple WHERE clause of the form "column = value".
    /// </summary>
    /// <param name="where">The WHERE clause string.</param>
    /// <param name="column">Output: the column name.</param>
    /// <param name="value">Output: the value.</param>
    /// <returns>True if successfully parsed, false otherwise.</returns>
    private static bool TryParseSimpleWhereClause(string where, out string column, out object value)
    {
        column = string.Empty;
        value = string.Empty;

        if (string.IsNullOrWhiteSpace(where))
            return false;

        ReadOnlySpan<char> span = where;

        // ✅ FIX: Do NOT attempt to parse compound WHERE clauses (AND/OR).
        // Splitting on '=' would include the rest of the compound expression in the value,
        // causing the early-WHERE optimization to use a corrupted comparison value and
        // incorrectly skip matching records.
        // PERF: span scan — no ToUpperInvariant allocation on the point-lookup hot path.
        if (span.Contains(" AND ", StringComparison.OrdinalIgnoreCase) ||
            span.Contains(" OR ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Handle: column = value (must contain exactly one '=' like the old Split('=', 2) behavior).
        // The value half is judged by the same helper the SQL batch classifier uses, so "what this
        // resolver accepts" has one definition rather than two that can drift (session 76).
        int eq = span.IndexOf('=');
        if (eq <= 0 || !IsSimpleWhereValueSpan(span[(eq + 1)..]))
        {
            return false;
        }

        ReadOnlySpan<char> colSpan = span[..eq].Trim().Trim("\"[]`".AsSpan());

        // The value stays as written: Unquote below removes exactly one pair of quotes and collapses SQL doubling
        // (''), so a value holding an apostrophe resolves to the same key it was stored under. Trimming the quote
        // characters here left the doubling in place and stripped every edge quote (known issue 7).
        ReadOnlySpan<char> valSpan = span[(eq + 1)..].Trim();

        // A comparison collation on the value ('alice' COLLATE NOCASE) is not part of the key: a simple lookup would
        // have taken the whole tail as the value and matched nothing. Leave it to the full scan, where the condition
        // compiler applies the collation.
        if (valSpan.Contains(" COLLATE ", StringComparison.OrdinalIgnoreCase) ||
            valSpan.StartsWith("COLLATE ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (colSpan.IsEmpty || valSpan.IsEmpty)
        {
            return false;
        }

        // Normalize alias-qualified references (e.g., b.Url -> Url)
        // so simple-WHERE fast paths (hash index / PK lookup) can match
        // actual table column names.
        int dotIdx = colSpan.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < colSpan.Length - 1)
        {
            colSpan = colSpan[(dotIdx + 1)..].Trim("\"[]`".AsSpan());
        }

        // A bare identifier on the right is not a key literal: it can name another column (`b = a`) or a keyword
        // (`NULL`, `TRUE`). Let the predicate evaluator decide the comparison instead of a key lookup for the text
        // of the identifier (issue #1163).
        if (IsBareIdentifierValue(valSpan))
        {
            return false;
        }

        column = colSpan.ToString();
        value = SqlLiteralScanner.Unquote(valSpan.ToString());
        return true;
    }

    /// <summary>Whether a WHERE value span is an unquoted bare identifier (letters, digits, <c>_</c>, <c>$</c>).</summary>
    private static bool IsBareIdentifierValue(ReadOnlySpan<char> valSpan)
    {
        valSpan = valSpan.Trim();
        if (valSpan.IsEmpty || !(char.IsLetter(valSpan[0]) || valSpan[0] == '_'))
        {
            return false;
        }

        foreach (char c in valSpan)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Converts the value half of a simple <c>column = value</c> predicate into the key a hash index of
    /// <paramref name="type"/> stores. Returns <c>false</c> when the literal is not a direct value of that type —
    /// <c>1e1</c> on an INTEGER column, <c>-(-10)</c>, <c>10.0</c> or a text literal — because SQLite's affinity
    /// still decides those comparisons (issue #1098: <c>UPDATE … WHERE n = 1e1</c> took the hash-index fast path
    /// with the unparsed text as key, found no entry and reported no row updated, while SELECT and DELETE answered
    /// row 1). Callers fall back to the full predicate for such literals.
    /// </summary>
    /// <param name="value">The literal text, already unquoted.</param>
    /// <param name="type">The column's declared type.</param>
    /// <param name="key">The index key when the literal converts directly.</param>
    /// <returns><c>true</c> when the key is usable for an index lookup.</returns>
    private static bool TryConvertSimpleWhereKey(string value, DataType type, out object key)
    {
        switch (type)
        {
            case DataType.Integer when int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var integer):
                key = integer;
                return true;
            case DataType.Long when long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var longValue):
                key = longValue;
                return true;
            case DataType.Real when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var real):
                key = real;
                return true;
            case DataType.Boolean when bool.TryParse(value, out var flag):
                key = flag;
                return true;
            case DataType.Integer or DataType.Long or DataType.Real or DataType.Boolean:
                key = string.Empty;
                return false;
            default:
                key = ParseValueForHashLookup(value, type);
                return true;
        }
    }

    /// <summary>
    /// The acceptance rules this class applies to the <b>value half</b> of a simple <c>column = value</c>
    /// predicate: it must be non-empty, carry no further <c>'='</c> (one predicate holds one) and no
    /// space-delimited <c>AND</c>/<c>OR</c> token (a compound expression must not be mistaken for a value).
    /// <para>
    /// Shared on purpose (session 76): <see cref="TryParseSimpleWhereClause"/> calls it on the text it was
    /// handed, and the SQL batch classifier calls it on the literal of a canonical
    /// <c>UPDATE … WHERE &lt;col&gt; = &lt;literal&gt;</c> statement before it claims that literal as a
    /// structured key. The classifier's two spans are the same halves the text path would have split,
    /// so both callers accept exactly the same predicates — and a statement the text resolver would have
    /// rejected keeps the text route instead of silently taking a different one.
    /// </para>
    /// </summary>
    /// <param name="valSpan">The value half, quoted and/or untrimmed as the caller holds it.</param>
    /// <returns>True when a simple-predicate value may be taken from this span.</returns>
    internal static bool IsSimpleWhereValueSpan(ReadOnlySpan<char> valSpan)
    {
        if (valSpan.IsEmpty)
        {
            return false;
        }

        // Fast path: a bare numeric body (digits, sign, decimal point, exponent — the predicate a canonical
        // `WHERE id = 12345` carries) contains neither '=' nor the letters of a top-level " AND " / " OR "
        // keyword, so the three scans below are skipped.
        bool numeric = true;
        for (int i = 0; i < valSpan.Length; i++)
        {
            char c = valSpan[i];
            if (!(char.IsAsciiDigit(c) || c is '+' or '-' or '.' or 'e' or 'E'))
            {
                numeric = false;
                break;
            }
        }

        if (numeric)
        {
            return true;
        }

        if (valSpan.IndexOf('=') >= 0)
        {
            return false;
        }

        return !valSpan.Contains(" AND ", StringComparison.OrdinalIgnoreCase) &&
            !valSpan.Contains(" OR ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Tries to parse a range WHERE clause for B-tree optimization.
    /// Supports: "age > 30", "salary BETWEEN 50000 AND 100000", "age >= 25", etc.
    /// </summary>
    private static bool TryParseRangeWhereClause(
        string where,
        out string column,
        out string rangeStart,
        out string rangeEnd)
    {
        column = string.Empty;
        rangeStart = string.Empty;
        rangeEnd = string.Empty;

        if (string.IsNullOrWhiteSpace(where))
            return false;

        where = where.Trim();

        // Handle: column BETWEEN x AND y
        if (where.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase))
        {
            var parts = where.Split(new[] { "BETWEEN", "AND" },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 3)
            {
                column = parts[0];
                rangeStart = SqlLiteralScanner.Unquote(parts[1].Trim());
                rangeEnd = SqlLiteralScanner.Unquote(parts[2].Trim());
                return true;
            }
        }

        // Handle: column >= value
        if (where.Contains(">="))
        {
            var parts = where.Split(new[] { ">=" }, StringSplitOptions.None);
            if (parts.Length == 2)
            {
                column = parts[0].Trim();
                rangeStart = SqlLiteralScanner.Unquote(parts[1].Trim());
                rangeEnd = "9999999999"; // Large number for upper bound
                return true;
            }
        }

        // Handle: column > value
        if (where.Contains('>') && !where.Contains('='))
        {
            var parts = where.Split('>');

            if (parts.Length == 2)
            {
                column = parts[0].Trim();
                rangeStart = SqlLiteralScanner.Unquote(parts[1].Trim());
                rangeEnd = "9999999999";
                return true;
            }
        }

        // Handle: column <= value
        if (where.Contains("<="))
        {
            var parts = where.Split(new[] { "<=" }, StringSplitOptions.None);
            if (parts.Length == 2)
            {
                column = parts[0].Trim();
                rangeStart = "0"; // Minimum value
                rangeEnd = SqlLiteralScanner.Unquote(parts[1].Trim());
                return true;
            }
        }

        // Handle: column < value
        if (where.Contains('<') && !where.Contains('='))
        {
            var parts = where.Split('<');
            if (parts.Length == 2)
            {
                column = parts[0].Trim();
                rangeStart = "0";
                rangeEnd = SqlLiteralScanner.Unquote(parts[1].Trim());
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses a value string to the appropriate type for B-tree lookup.
    /// </summary>
    private static object? ParseValueForBTreeLookup(string value, DataType type)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        try
        {
            return type switch
            {
                // ✅ FIX: Use long for integer parsing to handle large range bounds like "9999999999"
                // Then convert to int if within range, otherwise keep as long
                DataType.Integer => ParseIntegerSafe(value),
                DataType.Long => long.Parse(value),
                DataType.Real => double.Parse(value),
                DataType.Decimal => decimal.Parse(value),
                DataType.String => value,
                // issue #922: UTC instant the text denotes — DateTime.Parse(…, InvariantCulture) reads '…Z' as local time
                DataType.DateTime => SqlLiteralFormatter.ParseUtc(value),
                _ => value
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// ✅ NEW: Safely parses integer values, handling overflow by using long if needed.
    /// This allows range queries like "age > 30" with upper bound "9999999999".
    /// </summary>
    private static object ParseIntegerSafe(string value)
    {
        // Try int first (most common case)
        if (int.TryParse(value, out int intValue))
        {
            return intValue;
        }

        // If too large for int, use long (for range bounds like "9999999999")
        if (long.TryParse(value, out long longValue))
        {
            // ✅ FIX: For integer columns, clamp large values to int.MaxValue
            // This is safe for range upper bounds: "age < 9999999999" = "age < int.MaxValue"
            if (longValue > int.MaxValue)
            {
                return int.MaxValue;
            }
            if (longValue < int.MinValue)
            {
                return int.MinValue;
            }
            return (int)longValue;  // Safe cast: within int range
        }

        // Fallback: return int max value for upper bounds
        return int.MaxValue;
    }

    /// <summary>
    /// Deduplicates a list of rows by primary key.
    /// For UPDATE operations that may create multiple versions, only keeps the latest version per PK.
    /// </summary>
    internal List<Dictionary<string, object>> DeduplicateByPrimaryKey(List<Dictionary<string, object>> results)
    {
        // v2: 0-1 rows can never contain duplicates — return as-is to avoid HashSet/List allocations
        // on every point lookup (the common read path).
        if (this.PrimaryKeyIndex < 0 || results.Count <= 1)
            return results;

        var pkCol = this.Columns[this.PrimaryKeyIndex];
        var seen = new HashSet<string>();
        var deduplicated = new List<Dictionary<string, object>>();

        foreach (var row in results)
        {
            if (row.TryGetValue(pkCol, out var pkVal) && pkVal != null)
            {
                var pkStr = pkVal.ToString() ?? string.Empty;
                if (seen.Add(pkStr))
                {
                    deduplicated.Add(row);
                }
            }
            else
            {
                deduplicated.Add(row);
            }
        }

        return deduplicated;
    }

    /// <summary>
    /// Deserializes a byte array into a row dictionary.
    /// Uses ReadTypedValueFromSpan to parse column values.
    /// ✅ OPTIMIZED: Uses SIMD batch deserialization for numeric columns.
    /// </summary>
    private Dictionary<string, object>? DeserializeRow(byte[] data, bool includeInternalRowId = true)
    {
        if (data == null || data.Length == 0)
            return null;

        // ✅ OPTIMIZED: Use SIMD batch deserialization when beneficial
        return DeserializeRowWithSimd(data.AsSpan(), includeInternalRowId);
    }

    /// <summary>
    /// Test seam (issue #981): replaces the comparer <see cref="ApplyOrdering"/> sorts with, so a test can make a
    /// comparison throw and prove the statement fails instead of returning the rows in insertion order.
    /// </summary>
    internal static IComparer<object?>? OrderingComparerOverride { get; set; }

    /// <summary>
    /// Applies ORDER BY to a list of rows.
    /// </summary>
    private static List<Dictionary<string, object>> ApplyOrdering(
        List<Dictionary<string, object>> results,
        string? orderBy,
        bool asc)
    {
        if (string.IsNullOrEmpty(orderBy) || results.Count == 0)
            return results;

        // Issue #981: a sort that throws fails the statement. The catch that returned `results` answered a failed
        // ORDER BY with the rows in insertion order — a wrong order, not an error.
        // Sort using LINQ with custom comparer (cast to IComparer<object?> for nullability)
        var comparer = OrderingComparerOverride ?? (IComparer<object?>)Comparer<object>.Default;
        var sorted = asc
            ? results.OrderBy(r => r.TryGetValue(orderBy, out var val) ? val : null, comparer)
            : results.OrderByDescending(r => r.TryGetValue(orderBy, out var val) ? val : null, comparer);

        try
        {
            return sorted.ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException(
                $"ORDER BY {orderBy} could not sort the rows: {ex.Message} The statement fails instead of returning rows in an unrelated order (issue #981).",
                ex);
        }
    }
}
