// <copyright file="PgParameterDecoder.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Text;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// A Bind parameter the server cannot decode: its binary type is not supported (SQLSTATE 0A000), or its bytes are
/// not a valid value of the type (22P03, invalid_binary_representation).
/// </summary>
internal sealed class PgParameterException(string sqlState, string message) : Exception(message)
{
    /// <summary>Gets the SQLSTATE to report.</summary>
    public string SqlState { get; } = sqlState;
}

/// <summary>
/// Decodes a Bind message's parameter values. A text-format value (format code 0) stays a string, as before; a
/// binary-format value (format code 1, how Npgsql sends every typed parameter) is decoded by the type OID Parse gave
/// the parameter, into the CLR value the engine binds (as the gRPC endpoint's parameters are).
/// </summary>
internal static class PgParameterDecoder
{
    private const long MicrosecondsPerTick = 10;

    /// <summary>SQLSTATE for a binary parameter whose bytes are not a valid value of its type.</summary>
    private const string InvalidBinaryRepresentation = "22P03";

    /// <summary>The PostgreSQL epoch, which binary dates and timestamps count from.</summary>
    private static readonly DateTime PostgresEpoch = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>
    /// The format code of parameter <paramref name="index"/>: Bind gives none (all text), one (for every parameter)
    /// or one per parameter.
    /// </summary>
    /// <param name="formats">Bind's parameter format codes.</param>
    /// <param name="index">The parameter's position.</param>
    /// <returns>0 for text, 1 for binary.</returns>
    public static short FormatOf(IReadOnlyList<short> formats, int index) => formats.Count switch
    {
        0 => 0,
        1 => formats[0],
        _ => index < formats.Count ? formats[index] : (short)0,
    };

    /// <summary>
    /// Decodes one parameter value.
    /// </summary>
    /// <param name="value">The value's bytes.</param>
    /// <param name="format">Its format code.</param>
    /// <param name="typeOid">The type OID Parse gave the parameter, or 0 when it gave none.</param>
    /// <returns>The value to bind.</returns>
    /// <exception cref="PgParameterException">A binary value the server cannot decode.</exception>
    public static object Decode(ReadOnlySpan<byte> value, short format, int typeOid)
    {
        if (format == 0)
        {
            return Encoding.UTF8.GetString(value);
        }

        return typeOid switch
        {
            16 => Fixed(value, 1, typeOid)[0] != 0,
            17 => value.ToArray(),
            18 or 19 or 25 or 114 or 1042 or 1043 => Encoding.UTF8.GetString(value),
            3802 => Encoding.UTF8.GetString(value.Length > 0 && value[0] == 1 ? value[1..] : value), // jsonb, version 1
            20 => BinaryPrimitives.ReadInt64BigEndian(Fixed(value, 8, typeOid)),
            21 => (int)BinaryPrimitives.ReadInt16BigEndian(Fixed(value, 2, typeOid)),
            23 => BinaryPrimitives.ReadInt32BigEndian(Fixed(value, 4, typeOid)),
            26 => (long)BinaryPrimitives.ReadUInt32BigEndian(Fixed(value, 4, typeOid)),
            700 => (double)BinaryPrimitives.ReadSingleBigEndian(Fixed(value, 4, typeOid)),
            701 => BinaryPrimitives.ReadDoubleBigEndian(Fixed(value, 8, typeOid)),
            1700 => DecodeNumeric(value),
            2950 => new Guid(Fixed(value, 16, typeOid), bigEndian: true),
            1082 => PostgresEpoch.AddDays(BinaryPrimitives.ReadInt32BigEndian(Fixed(value, 4, typeOid))),
            1114 => DecodeTimestamp(Fixed(value, 8, typeOid), DateTimeKind.Unspecified),
            1184 => DecodeTimestamp(Fixed(value, 8, typeOid), DateTimeKind.Utc),
            0 => throw new PgParameterException("0A000", "a binary parameter needs its type given in Parse"),
            _ => throw new PgParameterException("0A000", $"binary format for parameters of type {typeOid} is not supported"),
        };
    }

    /// <summary>The value, when it has the type's fixed binary length.</summary>
    private static ReadOnlySpan<byte> Fixed(ReadOnlySpan<byte> value, int length, int typeOid) => value.Length == length
        ? value
        : throw new PgParameterException(InvalidBinaryRepresentation, $"a binary value of type {typeOid} must be {length} bytes, not {value.Length}");

    private static DateTime DecodeTimestamp(ReadOnlySpan<byte> value, DateTimeKind kind)
    {
        var microseconds = BinaryPrimitives.ReadInt64BigEndian(value);
        return DateTime.SpecifyKind(PostgresEpoch.AddTicks(microseconds * MicrosecondsPerTick), kind);
    }

    /// <summary>
    /// Decodes a binary numeric: digit count, weight (of the first digit, in powers of 10000), sign, display scale,
    /// then the base-10000 digits.
    /// </summary>
    private static decimal DecodeNumeric(ReadOnlySpan<byte> value)
    {
        if (value.Length < 8)
        {
            throw new PgParameterException(InvalidBinaryRepresentation, "a binary numeric is at least 8 bytes");
        }

        var digitCount = BinaryPrimitives.ReadInt16BigEndian(value);
        var weight = BinaryPrimitives.ReadInt16BigEndian(value[2..]);
        var sign = BinaryPrimitives.ReadUInt16BigEndian(value[4..]);
        var scale = BinaryPrimitives.ReadInt16BigEndian(value[6..]);
        if (digitCount < 0 || value.Length != 8 + (digitCount * 2) || scale < 0)
        {
            throw new PgParameterException(InvalidBinaryRepresentation, "a binary numeric's length does not match its digit count");
        }

        if (sign == 0xC000)
        {
            throw new PgParameterException(InvalidBinaryRepresentation, "NaN is not a supported numeric value");
        }

        if (sign is not (0x0000 or 0x4000))
        {
            throw new PgParameterException(InvalidBinaryRepresentation, $"a binary numeric's sign {sign:X4} is not valid");
        }

        try
        {
            var result = 0m;
            for (var i = 0; i < digitCount; i++)
            {
                var digit = BinaryPrimitives.ReadInt16BigEndian(value[(8 + (i * 2))..]);
                result += digit * Power10000(weight - i);
            }

            result = Math.Round(result, Math.Min((int)scale, 28));
            return sign == 0x4000 ? -result : result;
        }
        catch (OverflowException)
        {
            throw new PgParameterException("22003", "the numeric value is out of range for a decimal");
        }
    }

    /// <summary>10000 raised to <paramref name="exponent"/>, which may be negative.</summary>
    private static decimal Power10000(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < Math.Abs(exponent); i++)
        {
            result = exponent > 0 ? result * 10000m : result / 10000m;
        }

        return result;
    }
}
