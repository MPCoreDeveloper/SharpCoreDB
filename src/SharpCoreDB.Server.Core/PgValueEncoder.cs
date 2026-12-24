// <copyright file="PgValueEncoder.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Writes a value as a DataRow cell of the PostgreSQL wire protocol, in the type its column was described with and the
/// format the client asked for at Bind: binary as PostgreSQL's send functions write it, text as its output functions
/// do. Text never depends on the server's culture: a client parses <c>150.5</c>, not <c>150,5</c>.
/// </summary>
internal static class PgValueEncoder
{
    /// <summary>The text format code.</summary>
    public const short Text = 0;

    /// <summary>The binary format code.</summary>
    public const short Binary = 1;

    private const int Bool = 16;
    private const int Bytea = 17;
    private const int Int8 = 20;
    private const int Int2 = 21;
    private const int Int4 = 23;
    private const int Oid = 26;
    private const int Float4 = 700;
    private const int Float8 = 701;
    private const int Timestamp = 1114;
    private const int Numeric = 1700;
    private const int Uuid = 2950;

    // PostgreSQL's epoch for timestamps: microseconds since 2000-01-01 00:00:00.
    private static readonly DateTime PostgresEpoch = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    /// <summary>
    /// The format of a result column from Bind's codes: none means text for every column, one applies to every
    /// column, otherwise one per column.
    /// </summary>
    public static short FormatOf(IReadOnlyList<short> formats, int column) => formats.Count switch
    {
        0 => Text,
        1 => formats[0],
        _ => column < formats.Count ? formats[column] : Text,
    };

    /// <summary>
    /// The cell for a value, or <see langword="null"/> for SQL NULL, which the writer sends as length -1.
    /// </summary>
    public static byte[]? Encode(object? value, int typeOid, short format)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        return format == Binary ? EncodeBinary(value, typeOid) : Encoding.UTF8.GetBytes(EncodeText(value));
    }

    /// <summary>A value in PostgreSQL's text output form.</summary>
    public static string EncodeText(object value) => value switch
    {
        bool b => b ? "t" : "f",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFzzz", CultureInfo.InvariantCulture),
        byte[] bytes => "\\x" + Convert.ToHexStringLower(bytes),
        Guid g => g.ToString("D"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static byte[] EncodeBinary(object value, int typeOid)
    {
        switch (typeOid)
        {
            case Int2:
            {
                var bytes = new byte[2];
                BinaryPrimitives.WriteInt16BigEndian(bytes, Convert.ToInt16(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Oid:
            {
                var bytes = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, Convert.ToUInt32(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Float4:
            {
                var bytes = new byte[4];
                BinaryPrimitives.WriteSingleBigEndian(bytes, Convert.ToSingle(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Int4:
            {
                var bytes = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(bytes, Convert.ToInt32(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Int8:
            {
                var bytes = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(bytes, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Float8:
            {
                var bytes = new byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                return bytes;
            }

            case Bool:
                return [Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? (byte)1 : (byte)0];

            case Bytea when value is byte[] bytes:
                return bytes;

            case Timestamp when AsDateTime(value) is { } dateTime:
            {
                var bytes = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(bytes, (dateTime - PostgresEpoch).Ticks / 10);
                return bytes;
            }

            case Numeric:
                return EncodeNumeric(Convert.ToDecimal(value, CultureInfo.InvariantCulture));

            case Uuid when AsGuid(value) is { } guid:
                return guid.ToByteArray(bigEndian: true);

            default:
                // text, and anything described as text: its binary form is its UTF-8 text.
                return Encoding.UTF8.GetBytes(EncodeText(value));
        }
    }

    // A DATETIME or GUID column's value reaches the wire as the engine stored it: a DateTime or Guid, or its text.
    private static DateTime? AsDateTime(object value) => value switch
    {
        DateTime dt => dt,
        DateTimeOffset dto => dto.UtcDateTime,
        string text when DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) => parsed,
        _ => null,
    };

    private static Guid? AsGuid(object value) => value switch
    {
        Guid g => g,
        string text when Guid.TryParse(text, out var parsed) => parsed,
        _ => null,
    };

    /// <summary>
    /// A decimal in PostgreSQL's binary numeric form: the digit count, the weight of the first digit, the sign, the
    /// display scale, then the digits in base 10000, without leading or trailing zero groups.
    /// </summary>
    private static byte[] EncodeNumeric(decimal value)
    {
        var scale = (value.ToString(CultureInfo.InvariantCulture).Split('.') is { Length: 2 } parts) ? parts[1].Length : 0;
        var negative = value < 0;
        var text = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var integral = dot < 0 ? text : text[..dot];
        var fraction = dot < 0 ? string.Empty : text[(dot + 1)..];

        // Groups of four digits, aligned on the decimal point.
        integral = integral == "0" ? string.Empty : integral.PadLeft((integral.Length + 3) / 4 * 4, '0');
        fraction = fraction.PadRight((fraction.Length + 3) / 4 * 4, '0');
        var groups = new List<short>();
        for (var i = 0; i < integral.Length; i += 4)
        {
            groups.Add(short.Parse(integral.AsSpan(i, 4), CultureInfo.InvariantCulture));
        }

        var weight = integral.Length / 4 - 1;
        for (var i = 0; i < fraction.Length; i += 4)
        {
            groups.Add(short.Parse(fraction.AsSpan(i, 4), CultureInfo.InvariantCulture));
        }

        // Leading zero groups of a pure fraction lower the weight; trailing zero groups are not sent.
        var lead = 0;
        while (lead < groups.Count && groups[lead] == 0)
        {
            lead++;
        }

        groups.RemoveRange(0, lead);
        weight -= lead;
        while (groups.Count > 0 && groups[^1] == 0)
        {
            groups.RemoveAt(groups.Count - 1);
        }

        if (groups.Count == 0)
        {
            weight = 0;
            negative = false;
        }

        var bytes = new byte[8 + groups.Count * 2];
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(0), (short)groups.Count);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(2), (short)weight);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), negative ? (ushort)0x4000 : (ushort)0);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(6), (short)scale);
        for (var i = 0; i < groups.Count; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(8 + i * 2), groups[i]);
        }

        return bytes;
    }
}
