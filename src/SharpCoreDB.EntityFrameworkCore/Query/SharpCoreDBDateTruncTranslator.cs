// <copyright file="SharpCoreDBDateTruncTranslator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Reflection;

/// <summary>
/// Issue #948: <c>EF.Functions.DateTrunc(part, value)</c> (this provider's extension, since EF Core 11.0.1 ships no
/// such method) translated to the engine's <c>strftime</c>: the engine has no <c>DATETRUNC</c>, and the truncation of
/// a date/time to a part is the format that leaves the coarser fields and zeroes the rest. A part the engine cannot
/// express (<c>week</c>, <c>quarter</c>, sub-second) raises a named "not supported by SharpCoreDB" error instead of
/// emitting SQL the engine would answer with NULL.
/// </summary>
public sealed class SharpCoreDBDateTruncTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator
{
    private static readonly MethodInfo _dateTruncMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.DateTrunc),
            [typeof(DbFunctions), typeof(string), typeof(DateTime)]);

    /// <summary>
    /// The <c>strftime</c> format per truncation part: the coarser fields kept and the rest zeroed, rendered in the
    /// round-trip (<c>o</c>) UTC text the columns store — every truncated instant has a zero fraction, so the format
    /// ends in <c>.0000000Z</c> and the result compares as text with a stored column or a bound parameter.
    /// </summary>
    private static readonly Dictionary<string, string> _formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["year"] = "%Y-01-01T00:00:00.0000000Z",
        ["month"] = "%Y-%m-01T00:00:00.0000000Z",
        ["day"] = "%Y-%m-%dT00:00:00.0000000Z",
        ["hour"] = "%Y-%m-%dT%H:00:00.0000000Z",
        ["minute"] = "%Y-%m-%dT%H:%M:00.0000000Z",
        ["second"] = "%Y-%m-%dT%H:%M:%S.0000000Z",
    };

    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method != _dateTruncMethod || arguments.Count != 3)
        {
            return null;
        }

        // arguments[0] is DbFunctions (ignored), [1] the part, [2] the value.
        if (arguments[1] is not SqlConstantExpression { Value: string part })
        {
            return null;
        }

        if (!_formats.TryGetValue(part.Trim(), out var format))
        {
            throw new NotSupportedException(
                $"EF.Functions.DateTrunc('{part}', …) is not supported by SharpCoreDB: the engine's strftime can " +
                "truncate to year, month, day, hour, minute or second.");
        }

        return SharpCoreDBStrftime.Render(_sqlExpressionFactory, format, arguments[2], typeof(DateTime));
    }
}
