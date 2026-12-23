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

            case Timestamp when value is DateTime dateTime:
            {
                var bytes = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(bytes, (dateTime - PostgresEpoch).Ticks / 10);
                return bytes;
            }

            case Uuid when value is Guid guid:
                return guid.ToByteArray(bigEndian: true);

            default:
                // text, and anything described as text: its binary form is its UTF-8 text.
                return Encoding.UTF8.GetBytes(EncodeText(value));
        }
    }
}
