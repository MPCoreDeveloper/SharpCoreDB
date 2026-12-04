// <copyright file="ColumnDefaultCodec.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

/// <summary>
/// Encodes a column's declared default into the variable tail that <c>ColumnDefinitionEntry.DefaultValueLength</c>
/// already reserves, so a single-file table keeps its <c>CREATE TABLE … DEFAULT</c> across a reopen.
/// <para>
/// This is not a format change: the table directory has always written
/// <c>FIXED_SIZE + DefaultValueLength + CheckLength</c> bytes per column and the loader has always skipped the tail,
/// while the writer stored a length of zero. A file written before this reads zero and therefore reports "no
/// default", which is exactly the behaviour those files had (issue #546).
/// </para>
/// <para>
/// Layout: one kind byte followed by the value bytes. Numbers are little-endian; text is UTF-8; a decimal travels as
/// its invariant string because it has no fixed binary width. A value of a type this codec does not model
/// (a folded <c>date('…')</c>, for example) is stored as its invariant text, which the column's type coercion
/// accepts on insert.
/// </para>
/// </summary>
internal static class ColumnDefaultCodec
{
    private const byte KindString = 1;
    private const byte KindInt32 = 2;
    private const byte KindInt64 = 3;
    private const byte KindDouble = 4;
    private const byte KindDecimal = 5;
    private const byte KindBoolean = 6;
    private const byte KindExpression = 7;

    /// <summary>
    /// Encodes a declared default. A column has at most one of a value and an expression; the expression wins when
    /// both are somehow present, because it is the one the insert path evaluates.
    /// </summary>
    /// <param name="value">The constant default, if the clause was a constant.</param>
    /// <param name="expression">The expression name, if the clause was an evaluable expression.</param>
    /// <returns>The payload, or an empty array when the column declares no default.</returns>
    internal static byte[] Encode(object? value, string? expression)
    {
        if (!string.IsNullOrEmpty(expression))
        {
            return Encoded(KindExpression, Encoding.UTF8.GetBytes(expression));
        }

        switch (value)
        {
            case null or DBNull:
                return [];

            case string text:
                return Encoded(KindString, Encoding.UTF8.GetBytes(text));

            case int integer:
            {
                var payload = new byte[5];
                payload[0] = KindInt32;
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1), integer);
                return payload;
            }

            case long longValue:
            {
                var payload = new byte[9];
                payload[0] = KindInt64;
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1), longValue);
                return payload;
            }

            case bool boolean:
                return Encoded(KindBoolean, [(byte)(boolean ? 1 : 0)]);

            case double real:
            {
                var payload = new byte[9];
                payload[0] = KindDouble;
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1), BitConverter.DoubleToInt64Bits(real));
                return payload;
            }

            case decimal number:
                return Encoded(KindDecimal, Encoding.UTF8.GetBytes(number.ToString(CultureInfo.InvariantCulture)));

            default:
                // A folded constant of another type (DateTime, Guid, …) keeps its text; the insert path coerces it
                // back through the column's declared type.
                return Encoded(KindString, Encoding.UTF8.GetBytes(
                    Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty));
        }
    }

    /// <summary>Decodes a payload written by <see cref="Encode"/>; an unknown kind reads as "no default".</summary>
    /// <param name="payload">The column's variable tail.</param>
    /// <param name="value">The constant default, when the payload holds one.</param>
    /// <param name="expression">The expression name, when the payload holds one.</param>
    internal static void Decode(ReadOnlySpan<byte> payload, out object? value, out string? expression)
    {
        value = null;
        expression = null;

        if (payload.Length < 2)
        {
            return;
        }

        var body = payload[1..];
        switch (payload[0])
        {
            case KindString:
                value = Encoding.UTF8.GetString(body);
                break;

            case KindInt32 when body.Length >= 4:
                value = BinaryPrimitives.ReadInt32LittleEndian(body);
                break;

            case KindInt64 when body.Length >= 8:
                value = BinaryPrimitives.ReadInt64LittleEndian(body);
                break;

            case KindDouble when body.Length >= 8:
                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(body));
                break;

            case KindDecimal:
                if (decimal.TryParse(Encoding.UTF8.GetString(body), NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                {
                    value = number;
                }

                break;

            case KindBoolean when body.Length >= 1:
                value = body[0] != 0;
                break;

            case KindExpression:
                var name = Encoding.UTF8.GetString(body);
                expression = string.IsNullOrEmpty(name) ? null : name;
                break;

            default:
                // Unknown kind (a newer writer, or a corrupt tail): report no default rather than guess.
                break;
        }
    }

    private static byte[] Encoded(byte kind, byte[] body)
    {
        var payload = new byte[body.Length + 1];
        payload[0] = kind;
        body.CopyTo(payload.AsSpan(1));
        return payload;
    }
}
