// <copyright file="TsqlSqlFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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
        or "OBJECT_ID" or "OBJECT_NAME" or "COL_NAME" or "DB_NAME" or "SCHEMA_NAME" or "TYPE_NAME"
        // Issue #942: the string group.
        or "CHARINDEX" or "PATINDEX" or "STUFF" or "REPLICATE" or "SPACE" or "LEFT" or "RIGHT" or "LEN"
        or "DATALENGTH" or "QUOTENAME"
        // Issue #942: the date/time group.
        or "DATEPART" or "DATENAME" or "DATEFROMPARTS" or "DATETIMEFROMPARTS" or "EOMONTH" or "ISDATE"
        // Issue #942: the system variables the @@ rewriter maps here.
        or "TRANCOUNT" or "TSQLERROR" or "TSQLVERSION" or "TSQLSERVERNAME" or "TSQLSPID"
        // Issue #942: the forms the CONVERT / TRY_CAST rewrites emit.
        or "TSQLCONVERTSTYLE" or "TSQLTRYCAST"
        // Issue #955: the JSON spellings (spec 015 FR-5).
        or "ISJSON" or "JSON_VALUE" or "JSON_QUERY" or "JSON_PATH_EXISTS" or "JSON_MODIFY"
        // Issue #1051: SQL Server 2025's JSON_CONTAINS.
        or "JSON_CONTAINS";

    /// <summary>Evaluates a T-SQL profile scalar function.</summary>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments, SqlParser? connection)
    {
        // The JSON spellings (issue #955) sit on the SQL/JSON value model and path evaluator of the epic.
        if (TsqlJsonFunctions.IsTsqlJsonFunction(upperName))
        {
            return TsqlJsonFunctions.Evaluate(upperName, arguments);
        }

        // The string group (issue #942) and the date group are their own methods, so the session and catalogue
        // functions below stay one readable switch.
        if (TryEvaluateTextFunction(upperName, arguments, out var textResult))
        {
            return textResult;
        }

        if (TryEvaluateDateFunction(upperName, arguments, out var dateResult))
        {
            return dateResult;
        }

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
            case "TRANCOUNT":
                RequireCount(upperName, arguments, 0);
                return connection?.HostDatabase?.IsBatchUpdateActive == true ? 1 : 0;
            case "TSQLERROR":
                // A statement that failed never reaches evaluation; a running one has no pending error.
                RequireCount(upperName, arguments, 0);
                return 0;
            case "TSQLVERSION":
                RequireCount(upperName, arguments, 0);
                return SqlServerVersionText;
            case "TSQLSERVERNAME":
                RequireCount(upperName, arguments, 0);
                return connection?.GetTsqlDatabaseName() ?? "SharpCoreDB";
            case "TSQLSPID":
                RequireCount(upperName, arguments, 0);
                return 1;
            default:
                throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a T-SQL SQL function");
        }
    }

    /// <summary>
    /// The T-SQL string group (issue #942), the conversion forms the <c>CONVERT</c>/<c>TRY_CAST</c> rewriters emit,
    /// and the shapes they share: <c>CHARINDEX</c>, <c>PATINDEX</c>, <c>STUFF</c>, <c>REPLICATE</c>, <c>SPACE</c>,
    /// <c>LEFT</c>, <c>RIGHT</c>, <c>LEN</c>, <c>DATALENGTH</c>, <c>QUOTENAME</c>, <c>TSQLCONVERTSTYLE</c>,
    /// <c>TSQLTRYCAST</c>.
    /// </summary>
    /// <param name="name">The function name, upper case.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <param name="result">The answer when the function belongs to this group.</param>
    /// <returns><see langword="true"/> when the function was one of this group.</returns>
    private static bool TryEvaluateTextFunction(string name, IReadOnlyList<object?> arguments, out object? result)
    {
        switch (name)
        {
            case "CHARINDEX":
                result = CharIndex(name, arguments);
                return true;
            case "PATINDEX":
                RequireCount(name, arguments, 2);
                result = PatIndex(arguments[0], arguments[1]);
                return true;
            case "STUFF":
                RequireCount(name, arguments, 4);
                result = Stuff(arguments[0], arguments[1], arguments[2], arguments[3]);
                return true;
            case "REPLICATE":
                RequireCount(name, arguments, 2);
                result = IsNull(arguments[0]) || IsNull(arguments[1]) || ToInt(arguments[1]) < 0
                    ? null
                    : string.Concat(System.Linq.Enumerable.Repeat(ToText(arguments[0]), ToInt(arguments[1])));
                return true;
            case "SPACE":
                RequireCount(name, arguments, 1);
                result = IsNull(arguments[0]) || ToInt(arguments[0]) < 0 ? null : new string(' ', ToInt(arguments[0]));
                return true;
            case "LEFT":
                RequireCount(name, arguments, 2);
                result = LeftOrRight(arguments[0], arguments[1], fromLeft: true);
                return true;
            case "RIGHT":
                RequireCount(name, arguments, 2);
                result = LeftOrRight(arguments[0], arguments[1], fromLeft: false);
                return true;
            case "LEN":
                // SQL Server's LEN excludes the trailing blanks; SQLite's LENGTH (the ANSI path) keeps them.
                RequireCount(name, arguments, 1);
                result = IsNull(arguments[0]) ? null : (long)ToText(arguments[0]).TrimEnd(' ').Length;
                return true;
            case "DATALENGTH":
                RequireCount(name, arguments, 1);
                result = DataLength(arguments[0]);
                return true;
            case "QUOTENAME":
                result = QuoteName(name, arguments);
                return true;
            case "TSQLCONVERTSTYLE":
                RequireCount(name, arguments, 3);
                result = ConvertWithStyle(arguments[0], ToText(arguments[1]), arguments[2]);
                return true;
            case "TSQLTRYCAST":
                RequireCount(name, arguments, 2);
                result = TryCast(arguments[0], ToText(arguments[1]));
                return true;
            default:
                result = null;
                return false;
        }
    }

    /// <summary>
    /// The T-SQL date group (issue #942): <c>DATEPART</c>, <c>DATENAME</c>, <c>DATEFROMPARTS</c>,
    /// <c>DATETIMEFROMPARTS</c>, <c>EOMONTH</c> and <c>ISDATE</c>.
    /// </summary>
    /// <param name="name">The function name, upper case.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <param name="result">The answer when the function belongs to this group.</param>
    /// <returns><see langword="true"/> when the function was one of this group.</returns>
    private static bool TryEvaluateDateFunction(string name, IReadOnlyList<object?> arguments, out object? result)
    {
        switch (name)
        {
            case "DATEPART":
                RequireCount(name, arguments, 2);
                result = DatePart(arguments[0], arguments[1]);
                return true;
            case "DATENAME":
                RequireCount(name, arguments, 2);
                result = DateName(arguments[0], arguments[1]);
                return true;
            case "DATEFROMPARTS":
                RequireCount(name, arguments, 3);
                result = DateFromParts(arguments);
                return true;
            case "DATETIMEFROMPARTS":
                RequireCount(name, arguments, 7);
                result = DateTimeFromParts(arguments);
                return true;
            case "EOMONTH":
                result = EndOfMonth(name, arguments);
                return true;
            case "ISDATE":
                RequireCount(name, arguments, 1);
                result = !IsNull(arguments[0]) && (arguments[0] is DateTime || TryParseDateTime(arguments[0], out _)) ? 1 : 0;
                return true;
            default:
                result = null;
                return false;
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

    /// <summary>What <c>@@VERSION</c> answers: SQL Server's shape, naming this engine as the server (issue #942).</summary>
    private const string SqlServerVersionText =
        "Microsoft SQL Server 2022 (SharpCoreDB T-SQL profile) - the sys.* catalogs and T-SQL functions of this engine";

    private static string ToText(object? value) =>
        value is null or DBNull ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static int ToInt(object? value) => Convert.ToInt32(value, CultureInfo.InvariantCulture);

    /// <summary><c>CHARINDEX(needle, haystack [, start])</c>: 1-based position, 0 when it is not there (issue #942).</summary>
    private static object? CharIndex(string upperName, IReadOnlyList<object?> arguments)
    {
        if (arguments.Count is not (2 or 3))
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }

        if (IsNull(arguments[0]) || IsNull(arguments[1]) || (arguments.Count == 3 && IsNull(arguments[2])))
        {
            return null;
        }

        string needle = ToText(arguments[0]);
        string haystack = ToText(arguments[1]);
        int start = arguments.Count == 3 ? ToInt(arguments[2]) : 1;
        if (needle.Length == 0 || start < 1 || start > haystack.Length)
        {
            // SQL Server answers 0 for an empty needle and for a start past the end (verified on SQL Server 2022).
            return 0;
        }

        int found = haystack.IndexOf(needle, start - 1, StringComparison.Ordinal);
        return found < 0 ? 0 : found + 1;
    }

    /// <summary><c>PATINDEX(pattern, text)</c>: 1-based position, 0 when the pattern is not there (issue #942).</summary>
    private static object? PatIndex(object? patternValue, object? textValue)
    {
        if (IsNull(patternValue) || IsNull(textValue))
        {
            return null;
        }

        string pattern = ToText(patternValue);
        string text = ToText(textValue);
        bool leadingWildcard = pattern.StartsWith('%');
        string rest = pattern.TrimStart('%');
        if (rest.Length == 0)
        {
            return text.Length == 0 ? 0 : 1;
        }

        // SQL Server anchors the pattern to both ends: without a leading '%' the match has to start at position 1
        // ('PATINDEX('c%','abc')' is 0), and with one the search reports where the rest of the pattern starts
        // ('PATINDEX('%b%','abc')' is 2, 'PATINDEX('%b','abc')' is 0 because 'abc' does not end in b).
        var regex = new StringBuilder("^");
        foreach (char c in rest)
        {
            regex.Append(c switch
            {
                '_' => ".",
                '%' => ".*",
                _ => Regex.Escape(c.ToString()),
            });
        }

        regex.Append('$');
        var compiled = new Regex(regex.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!leadingWildcard)
        {
            return compiled.IsMatch(text) ? 1 : 0;
        }

        for (int start = 0; start < text.Length; start++)
        {
            if (compiled.IsMatch(text[start..]))
            {
                return start + 1;
            }
        }

        return 0;
    }

    /// <summary><c>STUFF(text, start, length, replacement)</c>: delete then insert (issue #942).</summary>
    private static object? Stuff(object? textValue, object? startValue, object? lengthValue, object? replacement)
    {
        if (IsNull(textValue) || IsNull(startValue) || IsNull(lengthValue) || IsNull(replacement))
        {
            return null;
        }

        string text = ToText(textValue);
        int start = ToInt(startValue);
        int length = ToInt(lengthValue);
        if (start < 1 || start > text.Length || length < 0)
        {
            return null; // SQL Server answers NULL for a start outside the string
        }

        int removed = Math.Min(length, text.Length - (start - 1));
        return string.Concat(text.AsSpan(0, start - 1), ToText(replacement), text.AsSpan(start - 1 + removed));
    }

    /// <summary><c>LEFT(text, n)</c> and <c>RIGHT(text, n)</c> (issue #942).</summary>
    private static object? LeftOrRight(object? textValue, object? countValue, bool fromLeft)
    {
        if (IsNull(textValue) || IsNull(countValue))
        {
            return null;
        }

        int count = ToInt(countValue);
        if (count < 0)
        {
            return null;
        }

        string text = ToText(textValue);
        if (count >= text.Length)
        {
            return text;
        }

        return fromLeft ? text[..count] : text[^count..];
    }

    /// <summary><c>DATALENGTH(value)</c>: the byte count — UTF-8 for text, the array length for binary (issue #942).</summary>
    private static object? DataLength(object? value)
    {
        if (IsNull(value))
        {
            return null;
        }

        return value is byte[] bytes ? (long)bytes.Length : (long)Encoding.UTF8.GetByteCount(ToText(value));
    }

    /// <summary><c>QUOTENAME(name [, quote char])</c>: <c>[name]</c> by default, with the closing character doubled.</summary>
    private static object? QuoteName(string upperName, IReadOnlyList<object?> arguments)
    {
        if (arguments.Count is not (1 or 2))
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }

        if (IsNull(arguments[0]) || (arguments.Count == 2 && IsNull(arguments[1])))
        {
            return null;
        }

        string name = ToText(arguments[0]);
        if (name.Length > 128)
        {
            return null; // SQL Server's sysname limit
        }

        if (arguments.Count == 1)
        {
            return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
        }

        string quote = ToText(arguments[1]);
        if (quote.Length != 1)
        {
            return null;
        }

        char open = quote[0];
        char close = open == '[' ? ']' : open;
        return string.Concat(open.ToString(), name.Replace(close.ToString(), new string(close, 2), StringComparison.Ordinal), close.ToString());
    }

    /// <summary><c>DATEPART(part, date)</c> as an integer (issue #942).</summary>
    private static object? DatePart(object? partValue, object? dateValue)
    {
        if (IsNull(partValue) || IsNull(dateValue) || !TryParseDateTime(dateValue, out var date))
        {
            return null;
        }

        return DatePartOf(partValue, date);
    }

    /// <summary><c>DATENAME(part, date)</c>: the month and weekday names, the number as text for the rest (issue #942).</summary>
    private static object? DateName(object? partValue, object? dateValue)
    {
        if (IsNull(partValue) || IsNull(dateValue) || !TryParseDateTime(dateValue, out var date))
        {
            return null;
        }

        return DatePartName(partValue) switch
        {
            "month" => CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(date.Month),
            "weekday" => CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(date.DayOfWeek),
            _ => Convert.ToString(DatePartOf(partValue, date), CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The integer part SQL Server answers, with <c>weekday</c> under the default DATEFIRST 7 (Sunday is 1).</summary>
    private static int DatePartOf(object? partValue, DateTime date) => DatePartName(partValue) switch
    {
        "year" => date.Year,
        "quarter" => (date.Month - 1) / 3 + 1,
        "month" => date.Month,
        "dayofyear" => date.DayOfYear,
        "day" => date.Day,
        "week" => SqlWeek(date),
        "weekday" => (int)date.DayOfWeek + 1,
        "hour" => date.Hour,
        "minute" => date.Minute,
        "second" => date.Second,
        "millisecond" => date.Millisecond,
        _ => throw new InvalidOperationException($"Unknown T-SQL DATEPART part: {partValue}"),
    };

    private static string DatePartName(object? partValue) =>
        (partValue?.ToString() ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "yy" or "yyyy" or "year" or "years" => "year",
            "qq" or "q" or "quarter" or "quarters" => "quarter",
            "mm" or "m" or "month" or "months" => "month",
            "dy" or "y" or "dayofyear" => "dayofyear",
            "dd" or "d" or "day" or "days" => "day",
            "wk" or "ww" or "week" or "weeks" => "week",
            "dw" or "weekday" => "weekday",
            "hh" or "hour" or "hours" => "hour",
            "mi" or "n" or "minute" or "minutes" => "minute",
            "ss" or "s" or "second" or "seconds" => "second",
            "ms" or "millisecond" or "milliseconds" => "millisecond",
            var other => other,
        };

    /// <summary>SQL Server's <c>week</c>: week 1 is the week that holds 1 January (the DATEFIRST 7 default rule).</summary>
    private static int SqlWeek(DateTime date)
    {
        int januaryFirst = (int)new DateTime(date.Year, 1, 1).DayOfWeek; // Sunday = 0
        return ((date.DayOfYear + januaryFirst - 1) / 7) + 1;
    }

    /// <summary><c>DATEFROMPARTS(year, month, day)</c>; an impossible date answers NULL (issue #942).</summary>
    private static object? DateFromParts(IReadOnlyList<object?> arguments)
    {
        if (IsNull(arguments[0]) || IsNull(arguments[1]) || IsNull(arguments[2]))
        {
            return null;
        }

        try
        {
            return new DateTime(ToInt(arguments[0]), ToInt(arguments[1]), ToInt(arguments[2]));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary><c>DATETIMEFROMPARTS(y, m, d, h, mi, s, ms)</c>; an impossible value answers NULL (issue #942).</summary>
    private static object? DateTimeFromParts(IReadOnlyList<object?> arguments)
    {
        foreach (var argument in arguments)
        {
            if (IsNull(argument))
            {
                return null;
            }
        }

        try
        {
            return new DateTime(
                ToInt(arguments[0]), ToInt(arguments[1]), ToInt(arguments[2]),
                ToInt(arguments[3]), ToInt(arguments[4]), ToInt(arguments[5]), ToInt(arguments[6]));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>CONVERT(type, value, style)</c>: SQL Server's style codes for a character target (issue #942). A value that
    /// is already text passes through — SQL Server ignores the style when the source is a string (verified on SQL
    /// Server 2022: <c>CONVERT(VARCHAR, '2026-12-26 10:11:12', 120)</c> is the string itself).
    /// </summary>
    private static object? ConvertWithStyle(object? value, string type, object? styleValue)
    {
        if (IsNull(value) || IsNull(styleValue))
        {
            return null;
        }

        if (!type.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"CONVERT with a style code is only defined for character targets under the T-SQL profile (got {type}).");
        }

        if (value is string)
        {
            // A string source keeps its text; the style is ignored, as SQL Server does.
            return ToText(value);
        }

        if (!TryParseDateTime(value, out var date))
        {
            return null;
        }

        int style = ToInt(styleValue);
        return style switch
        {
            23 => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            101 => date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
            112 => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            120 => date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            126 => date.Millisecond == 0
                ? date.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
                : date.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            // SQL Server's own refusal for a style it does not know (issue #942): refused by name, not guessed.
            _ => throw new InvalidOperationException(
                $"CONVERT style {style} is not supported under the T-SQL profile."),
        };
    }

    /// <summary>
    /// <c>TRY_CAST(value AS type)</c> / <c>TRY_CONVERT(type, value)</c>: the cast when it works, NULL when it does
    /// not (issue #942).
    /// </summary>
    private static object? TryCast(object? value, string type)
    {
        if (IsNull(value))
        {
            return null;
        }

        string text = ToText(value);
        try
        {
            return type.ToUpperInvariant() switch
            {
                "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "TINYINT" => long.TryParse(
                    text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole) ? whole : null,
                "BIT" => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bit)
                    ? (bit != 0 ? 1 : 0)
                    : null,
                "DECIMAL" or "NUMERIC" or "FLOAT" or "REAL" or "MONEY" or "SMALLMONEY" => double.TryParse(
                    text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) ? real : null,
                "VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR" or "TEXT" or "NTEXT" or "UNIQUEIDENTIFIER" => text,
                "DATE" or "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "TIME" =>
                    TryParseDateTime(value, out var date) ? date : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    /// <summary><c>EOMONTH(date [, month offset])</c>: the last day of that month (issue #942).</summary>
    private static object? EndOfMonth(string upperName, IReadOnlyList<object?> arguments)
    {
        if (arguments.Count is not (1 or 2))
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }

        if (IsNull(arguments[0]) || (arguments.Count == 2 && IsNull(arguments[1])) ||
            !TryParseDateTime(arguments[0], out var date))
        {
            return null;
        }

        int months = arguments.Count == 2 ? ToInt(arguments[1]) : 0;
        return new DateTime(date.Year, date.Month, 1).AddMonths(months + 1).AddDays(-1);
    }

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
