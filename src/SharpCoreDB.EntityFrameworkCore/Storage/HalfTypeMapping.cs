// <copyright file="HalfTypeMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Storage;

using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Globalization;

/// <summary>
/// Issue #948: a <see cref="Half"/> property maps to the engine's <c>REAL</c> column, as EF Core 11's SQLite provider
/// does. The engine has no 16-bit float: the value travels as a <see cref="double"/> (every <see cref="Half"/> is
/// exactly representable in a <see cref="double"/>, so the round trip loses nothing) and the literal is the invariant
/// real the parameter binder and the parser both read.
/// </summary>
public sealed class HalfTypeMapping : RelationalTypeMapping
{
    /// <summary>The model-to-store converter: a <see cref="Half"/> is written as the <see cref="double"/> it equals.
    /// </summary>
    private static readonly ValueConverter<Half, double> HalfToDouble =
        new(value => (double)value, value => (Half)value);

    /// <summary>Initializes a new instance of the <see cref="HalfTypeMapping"/> class.</summary>
    public HalfTypeMapping()
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(typeof(Half), converter: HalfToDouble),
            "REAL",
            StoreTypePostfix.None,
            System.Data.DbType.Double))
    {
    }

    private HalfTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <summary>Formats a half-precision value as the invariant real literal the engine parses.</summary>
    /// <param name="value">The value to format.</param>
    /// <returns>The literal text, unquoted (<c>0.5</c>, <c>65504</c>).</returns>
    public static string FormatHalf(Half value) =>
        ((double)value).ToString("R", CultureInfo.InvariantCulture);

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new HalfTypeMapping(parameters);

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value) => value switch
    {
        // The converter has already turned the Half into a double on the literal path; both arms keep the literal
        // invariant, so a comma-decimal machine cannot write 0,5 into the statement.
        Half half => FormatHalf(half),
        double real => real.ToString("R", CultureInfo.InvariantCulture),
        _ => base.GenerateNonNullSqlLiteral(value),
    };
}
