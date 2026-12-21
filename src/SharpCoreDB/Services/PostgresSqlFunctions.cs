// <copyright file="PostgresSqlFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// The PostgreSQL profile scalar functions introduced in Phase 3 (spec 010): <c>NOW()</c>,
/// <c>gen_random_uuid()</c>, <c>lastval()</c> and a practical <c>to_char(value, pattern)</c> subset.
/// Shared by the scalar-expression evaluator and the AST/function fallback.
/// </summary>
internal static class PostgresSqlFunctions
{
    private static readonly Regex ToCharPattern = new(
        "HH24|HH12|YYYY|MONTH|Month|Mon|MON|Day|DY|SSSS|TZH|TZM|MI|SS|MS|US|YY|MM|DD|HH|TZ|AM|PM",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether <paramref name="upperName"/> is one of the PostgreSQL profile functions.</summary>
    internal static bool IsPostgresFunction(string upperName) => upperName is
        "NOW" or "GEN_RANDOM_UUID" or "LASTVAL" or "TO_CHAR";

    /// <summary>Evaluates a PostgreSQL profile scalar function.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <param name="lastInsertRowId">The connection's last inserted row id, for <c>lastval()</c>.</param>
    /// <returns>The function result.</returns>
    /// <exception cref="InvalidOperationException">The function received the wrong number of arguments.</exception>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments, long? lastInsertRowId)
    {
        switch (upperName)
        {
            case "NOW":
                RequireCount(upperName, arguments, 0);
                return DateTime.UtcNow;

            case "GEN_RANDOM_UUID":
                RequireCount(upperName, arguments, 0);
                return Guid.NewGuid().ToString();

            case "LASTVAL":
                RequireCount(upperName, arguments, 0);
                return lastInsertRowId;

            case "TO_CHAR":
                RequireCount(upperName, arguments, 2);
                return ToChar(arguments[0], arguments[1]);

            default:
                throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a PostgreSQL SQL function");
        }
    }

    private static void RequireCount(string upperName, IReadOnlyList<object?> arguments, int expected)
    {
        if (arguments.Count != expected)
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }
    }

    private static object? ToChar(object? value, object? pattern)
    {
        if (value is null or DBNull || pattern is null or DBNull)
        {
            return null;
        }

        DateTime dateTime = value switch
        {
            DateTime dt => dt,
            DateTimeOffset dto => dto.UtcDateTime,
            string text when DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var parsed) => parsed,
            _ => throw new InvalidOperationException("to_char() expects a date/time value"),
        };

        var dotNetFormat = ToCharPattern.Replace(pattern.ToString() ?? string.Empty, static match => match.Value switch
        {
            "HH24" => "HH",
            "HH12" or "HH" => "hh",
            "YYYY" => "yyyy",
            "YY" => "yy",
            "MM" => "MM",
            "DD" => "dd",
            "MI" => "mm",
            "SS" => "ss",
            "MS" => "fff",
            "US" => "ffffff",
            "MONTH" or "Month" => "MMMM",
            "Mon" or "MON" => "MMM",
            "Day" => "dddd",
            "DY" => "ddd",
            "TZ" => "zzz",
            "AM" or "PM" => "tt",
            _ => match.Value,
        });

        return dateTime.ToString(dotNetFormat, CultureInfo.InvariantCulture);
    }
}
