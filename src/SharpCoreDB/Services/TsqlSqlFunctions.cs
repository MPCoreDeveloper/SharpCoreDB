// <copyright file="TsqlSqlFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Globalization;

/// <summary>T-SQL profile scalar functions (spec 010 Phase 4): GETDATE, ISNULL, SCOPE_IDENTITY, DATEADD and DATEDIFF.</summary>
internal static class TsqlSqlFunctions
{
    private const string MonthUnit = "month";
    private const string QuarterUnit = "quarter";
    private const string MinuteUnit = "minute";
    private const string SecondUnit = "second";
    private const string MillisecondUnit = "millisecond";

    /// <summary>Whether <paramref name="upperName"/> is a T-SQL profile function.</summary>
    internal static bool IsTsqlFunction(string upperName) => upperName is
        "ISNULL" or "GETDATE" or "GETUTCDATE" or "SYSDATETIME" or "SCOPE_IDENTITY" or "DATEADD" or "DATEDIFF"
        or "OBJECT_ID" or "OBJECT_NAME" or "COL_NAME" or "DB_NAME" or "SCHEMA_NAME" or "TYPE_NAME";

    /// <summary>Evaluates a T-SQL profile scalar function.</summary>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments, SqlParser? connection)
    {
        switch (upperName)
        {
            case "ISNULL":
                RequireCount(upperName, arguments, 2);
                return IsNull(arguments[0]) ? arguments[1] : arguments[0];
            case "GETDATE" or "GETUTCDATE" or "SYSDATETIME":
                RequireCount(upperName, arguments, 0);
                return DateTime.UtcNow;
            case "SCOPE_IDENTITY":
                RequireCount(upperName, arguments, 0);
                return connection?.LastInsertRowId;
            case "DATEADD":
                RequireCount(upperName, arguments, 3);
                return DateAdd(arguments[0], arguments[1], arguments[2]);
            case "DATEDIFF":
                RequireCount(upperName, arguments, 3);
                return DateDiff(arguments[0], arguments[1], arguments[2]);
            case "OBJECT_ID":
                if (arguments.Count is not (1 or 2) || IsNull(arguments[0]))
                {
                    return null;
                }

                return connection?.GetTsqlObjectId(arguments[0]!.ToString() ?? string.Empty);
            case "OBJECT_NAME":
                // The inverse of OBJECT_ID(): the name behind a sys.* object_id (issue #937).
                if (arguments.Count != 1 || IsNull(arguments[0]))
                {
                    return null;
                }

                return connection?.GetTsqlObjectName(Convert.ToInt64(arguments[0], CultureInfo.InvariantCulture));
            case "COL_NAME":
                // The name behind a (object_id, column_id) pair, as sys.columns.column_id numbers it (issue #937).
                if (arguments.Count != 2 || IsNull(arguments[0]) || IsNull(arguments[1]))
                {
                    return null;
                }

                return connection?.GetTsqlColumnName(
                    Convert.ToInt64(arguments[0], CultureInfo.InvariantCulture),
                    Convert.ToInt64(arguments[1], CultureInfo.InvariantCulture));
            case "DB_NAME":
                if (arguments.Count > 1)
                {
                    throw new InvalidOperationException("wrong number of arguments to function db_name()");
                }

                return connection?.GetTsqlDatabaseName();
            case "SCHEMA_NAME":
                if (arguments.Count > 1)
                {
                    throw new InvalidOperationException("wrong number of arguments to function schema_name()");
                }

                return arguments.Count == 0 || (arguments[0] is not null and not DBNull &&
                    Convert.ToInt64(arguments[0], CultureInfo.InvariantCulture) == 1) ? "dbo" : null;
            case "TYPE_NAME":
                RequireCount(upperName, arguments, 1);
                return TypeName(arguments[0]);
            default:
                throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a T-SQL SQL function");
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

    private static bool IsNull(object? value) => value is null or DBNull;

    private static string? TypeName(object? value)
    {
        if (IsNull(value))
        {
            return null;
        }

        return Convert.ToInt64(value, CultureInfo.InvariantCulture) switch
        {
            56 or 48 => "int",
            127 => "bigint",
            231 or 239 => "nvarchar",
            61 or 42 => "datetime",
            104 => "bit",
            62 or 59 => "float",
            106 or 108 => "decimal",
            36 => "uniqueidentifier",
            165 or 173 => "varbinary",
            _ => null,
        };
    }

    private static object? DateAdd(object? unitValue, object? amountValue, object? dateValue)
    {
        if (IsNull(unitValue) || IsNull(amountValue) || IsNull(dateValue) ||
            !TryParseDateTime(dateValue, out var dateTime))
        {
            return null;
        }

        string unit = NormalizeUnit(unitValue);
        long amount = Convert.ToInt64(amountValue, CultureInfo.InvariantCulture);
        return unit switch
        {
            "day" => dateTime.AddDays(amount),
            "week" => dateTime.AddDays(amount * 7),
            MonthUnit => dateTime.AddMonths(checked((int)amount)),
            "year" => dateTime.AddYears(checked((int)amount)),
            QuarterUnit => dateTime.AddMonths(checked((int)(amount * 3))),
            "hour" => dateTime.AddHours(amount),
            MinuteUnit => dateTime.AddMinutes(amount),
            SecondUnit => dateTime.AddSeconds(amount),
            MillisecondUnit => dateTime.AddMilliseconds(amount),
            "microsecond" => dateTime.AddTicks(amount * 10),
            _ => throw new InvalidOperationException($"Unknown T-SQL DATEADD unit: {unitValue}"),
        };
    }

    private static long? DateDiff(object? unitValue, object? startValue, object? endValue)
    {
        if (IsNull(unitValue) || IsNull(startValue) || IsNull(endValue) ||
            !TryParseDateTime(startValue, out var start) || !TryParseDateTime(endValue, out var end))
        {
            return null;
        }

        return NormalizeUnit(unitValue) switch
        {
            "year" => end.Year - start.Year,
            QuarterUnit => (end.Year * 4 + (end.Month - 1) / 3) - (start.Year * 4 + (start.Month - 1) / 3),
            MonthUnit => (end.Year * 12 + end.Month) - (start.Year * 12 + start.Month),
            "day" => (long)(end.Date - start.Date).TotalDays,
            "week" => (long)((end.Date - start.Date).TotalDays / 7),
            "hour" => (long)(end - start).TotalHours,
            MinuteUnit => (long)(end - start).TotalMinutes,
            SecondUnit => (long)(end - start).TotalSeconds,
            MillisecondUnit => (long)(end - start).TotalMilliseconds,
            _ => throw new InvalidOperationException($"Unknown T-SQL DATEDIFF unit: {unitValue}"),
        };
    }

    private static string NormalizeUnit(object? value)
    {
        string unit = (value?.ToString() ?? string.Empty).Trim().ToLowerInvariant();
        return unit switch
        {
            "yy" or "yyyy" or "year" or "years" => "year",
            "qq" or "q" or QuarterUnit or "quarters" => QuarterUnit,
            "mm" or "m" or MonthUnit or "months" => MonthUnit,
            "dd" or "d" or "day" or "dayofyear" or "days" => "day",
            "wk" or "ww" or "week" or "weeks" => "week",
            "hh" or "hour" or "hours" => "hour",
            "mi" or "n" or MinuteUnit or "minutes" => MinuteUnit,
            "ss" or "s" or SecondUnit or "seconds" => SecondUnit,
            "ms" or MillisecondUnit or "milliseconds" => MillisecondUnit,
            "mcs" or "microsecond" or "microseconds" => "microsecond",
            _ => unit,
        };
    }

    private static bool TryParseDateTime(object? value, out DateTime result)
    {
        switch (value)
        {
            case DateTime dateTime:
                result = dateTime;
                return true;
            case DateTimeOffset offset:
                result = offset.UtcDateTime;
                return true;
            case string text when DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var parsed):
                result = parsed;
                return true;
            default:
                result = default;
                return false;
        }
    }
}
