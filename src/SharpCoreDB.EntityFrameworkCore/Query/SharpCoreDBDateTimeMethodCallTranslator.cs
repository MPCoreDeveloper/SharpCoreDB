// <copyright file="SharpCoreDBDateTimeMethodCallTranslator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Globalization;
using System.Reflection;

/// <summary>
/// Issue #948: EF Core 11's additional <see cref="DateTimeOffset"/> translations. The provider's model stores a
/// <see cref="DateTimeOffset"/> as its UTC instant written as text (the model's value converter), so the offset is a
/// label nothing keeps: <see cref="DateTimeOffset.ToOffset(TimeSpan)"/> changes only that label and answers the same
/// instant the column holds, and <c>new DateTimeOffset(dateTime[, offset])</c> writes the instant the arguments denote
/// (the date/time minus the offset) as text the <see cref="DateTimeOffset"/> mapping reads back. The constructor half
/// arrives as <see cref="SharpCoreDBDbFunctionsExtensions.MakeDateTimeOffset(DbFunctions, DateTime)"/>: EF Core 11.0.1
/// never hands a constructor to a provider's translator, so
/// <see cref="SharpCoreDBQueryTranslationPreprocessor"/> rewrites it.
/// </summary>
public sealed class SharpCoreDBDateTimeMethodCallTranslator(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslator
{
    /// <summary>
    /// Issue #948: <c>EF.Functions.MakeDateTimeOffset(value)</c>, the rewritten one-argument constructor.
    /// </summary>
    private static readonly MethodInfo _makeFromDateMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.MakeDateTimeOffset),
            [typeof(DbFunctions), typeof(DateTime)]);

    /// <summary>
    /// Issue #948: <c>EF.Functions.MakeDateTimeOffset(value, offset)</c>, the rewritten two-argument constructor.
    /// </summary>
    private static readonly MethodInfo _makeFromDateAndOffsetMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.MakeDateTimeOffset),
            [typeof(DbFunctions), typeof(DateTime), typeof(TimeSpan)]);

    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        // dto.ToOffset(offset): the instant is unchanged and the offset is not stored — the column is the answer.
        if (method.DeclaringType == typeof(DateTimeOffset) &&
            !method.IsConstructor &&
            method.Name == nameof(DateTimeOffset.ToOffset) &&
            instance is not null)
        {
            return instance;
        }

        // new DateTimeOffset(dateTime): an offset-less or UTC DateTime, which this provider reads as UTC. The query
        // preprocessor turns the constructor into this call (EF Core 11.0.1 hands constructors to no translator).
        if (method == _makeFromDateMethod && arguments.Count == 2)
        {
            return SharpCoreDBStrftime.Render(
                _sqlExpressionFactory, SharpCoreDBStrftime.InstantFormat, arguments[1], typeof(DateTimeOffset));
        }

        // new DateTimeOffset(dateTime, offset): dateTime is the clock face at that offset, so the instant is
        // dateTime - offset. Only a constant offset can be written into the engine's modifier.
        if (method == _makeFromDateAndOffsetMethod &&
            arguments.Count == 3 &&
            arguments[2] is SqlConstantExpression { Value: TimeSpan offset })
        {
            var modifier = OffsetModifier(offset);
            return SharpCoreDBStrftime.Render(
                _sqlExpressionFactory,
                SharpCoreDBStrftime.InstantFormat,
                arguments[1],
                typeof(DateTimeOffset),
                modifier is null ? [] : [modifier]);
        }

        return null;
    }

    /// <summary>
    /// The engine's <c>strftime</c> offset modifier for the instant <c>dateTime - offset</c>: <c>'-180 minutes'</c> for
    /// a +03:00 offset. <see langword="null"/> when the offset is zero (no modifier needed).
    /// </summary>
    /// <param name="offset">The offset the clock face was read at.</param>
    /// <returns>The modifier text, or <see langword="null"/> for a zero offset.</returns>
    private static string? OffsetModifier(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return null;
        }

        var minutes = -(offset.TotalMinutes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(minutes < 0 ? "-" : "+")}{Math.Abs(minutes).ToString("0.###", CultureInfo.InvariantCulture)} minutes");
    }
}
