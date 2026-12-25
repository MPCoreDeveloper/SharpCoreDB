// <copyright file="SqlLiteralFormatter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Globalization;

/// <summary>
/// Culture-invariant SQL text for values that are rendered into a statement: the one definition shared by
/// <c>ParameterBinder.FormatParameter</c>, <c>CompiledQueryExecutor.FormatParameterValue</c>,
/// <c>SqlFunctions.Quote</c> and <c>Table.FormatValue</c>.
/// <para>
/// Up to 2.1.4 each copy formatted on its own with the current culture: th-TH wrote the year 2026 as 2569 (its
/// Buddhist calendar), a <c>DateTimeOffset</c> became <c>'1/1/2026 12:30:15 PM +10:00'</c>, three copies dropped a
/// <c>DateTime</c>'s milliseconds, sv-SE wrote a negative number with U+2212 instead of '-', and a comma-decimal
/// culture wrote <c>1,5</c>. Dates use SQLite's canonical time-string form, which its date functions read.
/// </para>
/// <para>
/// The read side of the same contract is <see cref="TryParseUtc"/>: a <c>DATETIME</c> column is stored and compared as
/// the UTC instant the text denotes, so a timestamp written with <c>Z</c> or an offset keeps its instant instead of
/// being moved by the machine's own UTC offset (issue #922).
/// </para>
/// </summary>
internal static class SqlLiteralFormatter
{
    /// <summary>
    /// The styles every date/time text is read with: text without an offset is UTC (a <c>DATETIME</c> column holds
    /// UTC, which is what <c>Table.Serialization</c> has always written), and text with <c>Z</c> or an offset is
    /// converted to the UTC instant it denotes. <see cref="DateTimeStyles.None"/> — the old behaviour — reads
    /// <c>…Z</c> as <em>local</em> time and then relabels it UTC, which moves the value by the machine's offset
    /// behind UTC (issue #922: 12:00Z stored as 14:00 on a UTC+2 machine).
    /// </summary>
    private const DateTimeStyles UtcParseStyles =
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    /// <summary>SQLite's canonical date-time text, with milliseconds.</summary>
    internal const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>The canonical date-time text followed by the offset, which SQLite time strings accept as <c>[+-]HH:MM</c>.</summary>
    internal const string DateTimeOffsetFormat = "yyyy-MM-dd HH:mm:ss.fffzzz";

    /// <summary>Quoted literal of a <see cref="DateTime"/>.</summary>
    internal static string Literal(DateTime value) =>
        $"'{value.ToString(DateTimeFormat, CultureInfo.InvariantCulture)}'";

    /// <summary>Quoted literal of a <see cref="DateTimeOffset"/>.</summary>
    internal static string Literal(DateTimeOffset value) =>
        $"'{value.ToString(DateTimeOffsetFormat, CultureInfo.InvariantCulture)}'";

    /// <summary>Quoted literal of a <see cref="DateOnly"/>.</summary>
    internal static string Literal(DateOnly value) =>
        $"'{value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'";

    /// <summary>Quoted literal of a <see cref="TimeOnly"/>.</summary>
    internal static string Literal(TimeOnly value) =>
        $"'{value.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)}'";

    /// <summary>Unquoted, culture-invariant text of any other value (numbers, Guids, enums, …).</summary>
    internal static string Invariant(object value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// Parses date/time text to the UTC instant it denotes: <c>'…Z'</c> and <c>'…+02:00'</c> keep their instant, text
    /// without an offset is taken to be UTC (the zone a <c>DATETIME</c> column stores), and the result is always
    /// <see cref="DateTimeKind.Utc"/>.
    /// </summary>
    /// <param name="text">The date/time text.</param>
    /// <param name="value">The UTC value when the text is a date/time.</param>
    /// <returns><see langword="true"/> when the text parsed.</returns>
    internal static bool TryParseUtc(string text, out DateTime value) => TryParseUtc(text.AsSpan(), out value);

    /// <inheritdoc cref="TryParseUtc(string, out DateTime)"/>
    internal static bool TryParseUtc(ReadOnlySpan<char> text, out DateTime value)
    {
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, UtcParseStyles, out var parsed))
        {
            value = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>The throwing form of <see cref="TryParseUtc"/>.</summary>
    /// <param name="text">The date/time text.</param>
    /// <returns>The UTC value.</returns>
    /// <exception cref="FormatException">The text is not a date/time.</exception>
    internal static DateTime ParseUtc(string text) =>
        TryParseUtc(text, out var value)
            ? value
            : throw new FormatException($"'{text}' is not a valid date/time value.");
}
