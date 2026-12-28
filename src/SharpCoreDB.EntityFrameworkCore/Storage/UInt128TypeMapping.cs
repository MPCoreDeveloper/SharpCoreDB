// <copyright file="UInt128TypeMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Storage;

using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Globalization;

/// <summary>
/// Issue #948: a <see cref="UInt128"/> property maps to a 39-digit zero-padded <c>TEXT</c> column, the form EF Core
/// 11's SQLite provider uses. The engine has no 128-bit integer type, and text alone would order "10" before "9";
/// padded to the width of <see cref="UInt128.MaxValue"/> (39 digits) the lexical order of the stored text is the
/// numeric order, so <c>ORDER BY</c> and <c>&gt;</c>/<c>&lt;</c> comparisons in SQL agree with the CLR values.
/// </summary>
public sealed class UInt128TypeMapping : RelationalTypeMapping
{
    /// <summary>
    /// The number of digits <see cref="UInt128.MaxValue"/> takes: 340282366920938463463374607431768211455.
    /// </summary>
    public const int Width = 39;

    /// <summary>The model-to-store converter: the zero-padded invariant digits, and back.</summary>
    private static readonly ValueConverter<UInt128, string> UInt128ToText = new(
        value => Format(value),
        value => UInt128.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture));

    /// <summary>Initializes a new instance of the <see cref="UInt128TypeMapping"/> class.</summary>
    public UInt128TypeMapping()
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(typeof(UInt128), converter: UInt128ToText),
            "TEXT",
            StoreTypePostfix.None,
            System.Data.DbType.String))
    {
    }

    private UInt128TypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <summary>Formats an unsigned 128-bit value as its zero-padded 39-digit invariant text.</summary>
    /// <param name="value">The value to format.</param>
    /// <returns>The 39-character text (<c>000000000000000000000000000000000000042</c> for 42).</returns>
    public static string Format(UInt128 value) =>
        value.ToString(CultureInfo.InvariantCulture).PadLeft(Width, '0');

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new UInt128TypeMapping(parameters);

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value) => value switch
    {
        // The converter has already produced the padded text on the literal path; a raw UInt128 is padded here too.
        UInt128 number => $"'{Format(number)}'",
        string text => $"'{text}'",
        _ => base.GenerateNonNullSqlLiteral(value),
    };
}
