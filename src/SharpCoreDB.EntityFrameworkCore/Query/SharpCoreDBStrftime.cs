// <copyright file="SharpCoreDBStrftime.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

/// <summary>
/// Issue #948: the one place the provider builds the engine's <c>strftime</c> call. The engines's date functions are
/// SQLite's — <c>strftime('%Y-%m-%d %H:%M:%f', x, 'localtime')</c> renders an instant with milliseconds, and the
/// modifiers the engine implements (<c>localtime</c>, <c>±N minutes</c>) are passed as text literals after the value.
/// </summary>
internal static class SharpCoreDBStrftime
{
    /// <summary>
    /// The format the provider renders a UTC instant with: <c>%Y-%m-%dT%H:%M:%f0000Z</c>, which is the round-trip
    /// (<c>o</c>) text of a millisecond-aligned <see cref="DateTime"/> in UTC — the spelling the model's value
    /// converter stores and the parameter binder sends. Keeping the same spelling is what lets the engine compare a
    /// rendered instant with a parameter or a stored column as text (<c>WHERE strftime(…) = @p</c>). The engine's
    /// <c>datetime()</c> renders whole seconds only; <c>%f</c> keeps the millisecond.
    /// </summary>
    internal const string InstantFormat = "%Y-%m-%dT%H:%M:%f0000Z";

    /// <summary>
    /// The format for a clock face in the machine's local time (the <c>localtime</c> modifier): no zone suffix, since
    /// the text is no longer UTC.
    /// </summary>
    internal const string LocalFormat = "%Y-%m-%d %H:%M:%f";

    /// <summary>
    /// Builds <c>STRFTIME(format, value[, modifier…])</c> as an expression of <paramref name="returnType"/>.
    /// </summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    /// <param name="format">The <c>strftime</c> format.</param>
    /// <param name="value">The date/time expression to render.</param>
    /// <param name="returnType">The CLR type EF reads the rendered text as.</param>
    /// <param name="modifiers">Optional <c>strftime</c> modifiers.</param>
    /// <returns>The function call, typed <paramref name="returnType"/>.</returns>
    internal static SqlExpression Render(
        ISqlExpressionFactory sqlExpressionFactory,
        string format,
        SqlExpression value,
        Type returnType,
        params string[] modifiers)
    {
        var arguments = new List<SqlExpression> { sqlExpressionFactory.Constant(format), value };
        var propagate = new List<bool> { false, true };
        foreach (var modifier in modifiers)
        {
            arguments.Add(sqlExpressionFactory.Constant(modifier));
            propagate.Add(false);
        }

        return sqlExpressionFactory.Function(
            "STRFTIME", arguments, nullable: true, argumentsPropagateNullability: propagate, returnType);
    }
}
