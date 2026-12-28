// <copyright file="JsonIndexKey.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The keys a JSON path index buckets a row's extracted value under (issue #957).
/// <para>
/// The keys are built so that a lookup is a <em>superset</em> of what the predicate can match, never a subset: the
/// engine compares a number with a text that reads as a number as numbers (<c>CompareValues</c>), so a numeric-looking
/// text is filed under its text key <em>and</em> its numeric key, and a numeric lookup asks for both. A candidate the
/// predicate then rejects is filtered by the WHERE itself, so an extra key costs a comparison and a missing key would
/// cost a row.
/// </para>
/// </summary>
internal static class JsonIndexKey
{
    /// <summary>The key of a number, in the canonical text the bucket map uses.</summary>
    private const string NumberPrefix = "n:";

    /// <summary>The key of a text value.</summary>
    private const string TextPrefix = "s:";

    /// <summary>
    /// The keys a row's extracted value is filed under. A <see langword="null"/> value (the path selected nothing, or
    /// JSON <c>null</c>) has no key: an equality predicate never matches NULL.
    /// </summary>
    /// <param name="value">The value <c>json_extract</c> answered for the row.</param>
    /// <param name="keys">The list the keys are added to.</param>
    internal static void AddRowValueKeys(object? value, List<string> keys)
    {
        switch (value)
        {
            case null or DBNull:
                return;
            case string text:
                keys.Add(TextPrefix + text);
                if (TryParseNumber(text, out string numberKey))
                {
                    keys.Add(numberKey);
                }

                return;
            case bool flag:
                keys.Add(NumberPrefix + (flag ? "1" : "0"));
                return;
            case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                if (NumberKey(value) is { } numericKey)
                {
                    keys.Add(numericKey);
                }

                return;
            default:
                // A JSON object or array (its JSON text) or any other type: compared as text.
                keys.Add(TextPrefix + Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
        }
    }

    /// <summary>
    /// The keys an equality predicate's constant asks the index for — the same rule the rows were filed under, so
    /// <c>= 42</c> finds both the number 42 and the text <c>'42'</c>.
    /// </summary>
    /// <param name="constant">The constant the predicate compares against.</param>
    /// <param name="keys">The list the keys are added to.</param>
    internal static void AddConstantKeys(object? constant, List<string> keys)
    {
        if (constant is string text)
        {
            keys.Add(TextPrefix + text);
            if (TryParseNumber(text, out string numberKey))
            {
                keys.Add(numberKey);
            }

            return;
        }

        AddRowValueKeys(constant, keys);
    }

    /// <summary>The bucket key of a number, or <see langword="null"/> for a value with no numeric order.</summary>
    /// <param name="value">The number.</param>
    /// <returns>The canonical key.</returns>
    private static string? NumberKey(object value)
    {
        double number;
        try
        {
            number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException)
        {
            return null;
        }

        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            return null;
        }

        // Range check rather than an exact float equality (Sonar S1244): an integral value's fraction is below 1e-9.
        if (number >= long.MinValue && number <= long.MaxValue && Math.Abs(number - Math.Floor(number)) < 1e-9)
        {
            return NumberPrefix + ((long)number).ToString(CultureInfo.InvariantCulture);
        }

        return NumberPrefix + number.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a text as a number the engine would compare numerically against a number.</summary>
    /// <param name="text">The text.</param>
    /// <param name="key">The numeric key.</param>
    /// <returns><see langword="true"/> when the text reads as a number.</returns>
    private static bool TryParseNumber(string text, out string key)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            NumberKey(parsed) is { } numericKey)
        {
            key = numericKey;
            return true;
        }

        key = string.Empty;
        return false;
    }
}
