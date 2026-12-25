// <copyright file="SqlTemporalArithmetic.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Globalization;
using System.Linq;
using System.Text;

/// <summary>
/// ANSI SQL temporal arithmetic and the <c>INTERVAL 'n' UNIT</c> literal. Dates and timestamps are read from ISO text
/// (the typed literals) or a <see cref="DateTime"/> column; results are ISO text (dates as <c>yyyy-MM-dd</c>,
/// timestamps as <c>yyyy-MM-dd HH:mm:ss</c>) or a <see cref="SqlInterval"/> for a difference/combination.
/// </summary>
internal static class SqlTemporalArithmetic
{
    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
    ];

    /// <summary>
    /// Evaluates <c>+</c> or <c>-</c> when an operand is a temporal value or an interval:
    /// <c>DATE + INTERVAL</c>, <c>DATE - INTERVAL</c>, <c>TIMESTAMP ± INTERVAL</c>, <c>DATE - DATE</c> and
    /// <c>TIMESTAMP - TIMESTAMP</c> (differences are <see cref="SqlInterval"/> values). Returns <c>false</c> for
    /// operands the numeric evaluator should handle.
    /// </summary>
    public static bool TryEvaluate(string op, object? left, object? right, out object? result)
    {
        result = null;
        if (op is not ("+" or "-"))
        {
            return false;
        }

        if (left is SqlInterval leftInterval && right is SqlInterval rightInterval)
        {
            result = op == "+" ? leftInterval.Add(rightInterval) : leftInterval.Add(rightInterval.Negate());
            return true;
        }

        if (left is SqlInterval lInterval && op == "+" &&
            TryReadTemporal(right, out var rightValue, out var rightDateOnly))
        {
            result = Format(lInterval.AddTo(rightValue), rightDateOnly);
            return true;
        }

        if (right is SqlInterval rInterval && TryReadTemporal(left, out var leftValue, out var leftDateOnly))
        {
            var shifted = op == "+" ? rInterval.AddTo(leftValue) : rInterval.SubtractFrom(leftValue);
            result = Format(shifted, leftDateOnly);
            return true;
        }

        if (op == "-" &&
            TryReadTemporal(left, out var minuend, out _) &&
            TryReadTemporal(right, out var subtrahend, out _))
        {
            result = new SqlInterval(0, minuend - subtrahend);
            return true;
        }

        return false;
    }

    /// <summary>Reads an ISO date (<c>yyyy-MM-dd</c>), a timestamp (<c>yyyy-MM-dd HH:mm:ss</c>) or a DateTime value.</summary>
    public static bool TryReadTemporal(object? value, out DateTime date, out bool dateOnly)
    {
        date = default;
        dateOnly = false;
        switch (value)
        {
            case DateTime dateTime:
                date = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified);
                dateOnly = dateTime.TimeOfDay == TimeSpan.Zero;
                return true;
            case DateTimeOffset offset:
                date = offset.DateTime;
                dateOnly = offset.TimeOfDay == TimeSpan.Zero;
                return true;
            case string text:
                var trimmed = text.Trim();
                if (DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                {
                    dateOnly = true;
                    return true;
                }

                return DateTime.TryParseExact(
                    trimmed, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
            default:
                return false;
        }
    }

    /// <summary>
    /// Parses a whole <c>INTERVAL 'value' UNIT</c> literal (YEAR/MONTH/DAY/HOUR/MINUTE/SECOND, singular or plural).
    /// </summary>
    /// <param name="text">The expression text.</param>
    /// <param name="value">The interval when the text is one.</param>
    /// <returns><see langword="true"/> when the text is a well-formed interval literal.</returns>
    public static bool TryParseIntervalLiteral(string text, out object? value)
    {
        value = null;
        var s = text.Trim();
        if (!s.StartsWith("INTERVAL", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = s["INTERVAL".Length..].TrimStart();
        if (rest.Length == 0 || rest[0] != '\'')
        {
            return false;
        }

        var payload = new StringBuilder();
        int i = 1;
        bool closed = false;
        while (i < rest.Length)
        {
            if (rest[i] == '\'')
            {
                if (i + 1 < rest.Length && rest[i + 1] == '\'')
                {
                    payload.Append('\'');
                    i += 2;
                    continue;
                }

                closed = true;
                i++;
                break;
            }

            payload.Append(rest[i]);
            i++;
        }

        if (!closed)
        {
            return false;
        }

        var unit = rest[i..].Trim();
        if (unit.Length == 0 || unit.Any(char.IsWhiteSpace) || !SqlInterval.TryParse(payload.ToString(), unit, out var interval))
        {
            return false;
        }

        value = interval;
        return true;
    }

    /// <summary>
    /// The ISO-8601 text a result row shows for a DateTime value (a date alone at midnight). The fractional seconds
    /// belong to the value: a <c>DATETIME</c> column stores ticks, and formatting <c>12:00:00.250</c> as
    /// <c>12:00:00</c> lost them on the way out (issue #922 — a timestamp written with milliseconds read back
    /// without). The fraction is dropped only when it is zero, so the text for a whole-second value is unchanged.
    /// </summary>
    public static string FormatForResult(DateTime value)
    {
        if (value.TimeOfDay == TimeSpan.Zero)
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return value.Ticks % TimeSpan.TicksPerSecond == 0
            ? value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
    }

    private static string Format(DateTime value, bool dateOnly) =>
        (dateOnly && value.TimeOfDay == TimeSpan.Zero)
            ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
