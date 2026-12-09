// <copyright file="ColumnSchemaTailCodec.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

/// <summary>
/// Encodes the column schema facts that have no field of their own into the variable tail that
/// <c>ColumnDefinitionEntry.CheckLength</c> already reserves — the column-level <c>CHECK</c> expression and the locale
/// name of a <c>COLLATE LOCALE('…')</c> column.
/// <para>
/// This is not a format change. The table directory has always written
/// <c>FIXED_SIZE + DefaultValueLength + CheckLength</c> bytes per column and every reader has always skipped the check
/// tail, while the writer stored a length of zero; a file written before this reads a zero length and therefore
/// reports "no check" and "no locale", which is exactly the behaviour those files had. A newer reader parses the tail
/// as a sequence of <c>[kind:1][length:4][payload]</c> records and skips any kind it does not know, so a later field
/// can be added the same way.
/// </para>
/// <para>
/// The default value keeps its own <c>DefaultValueLength</c>-sized prefix so an older reader still decodes it exactly
/// as before — the extras come after it and are covered by <c>CheckLength</c>.
/// </para>
/// </summary>
internal static class ColumnSchemaTailCodec
{
    private const byte KindCheck = 1;
    private const byte KindLocale = 2;
    private const int HeaderSize = 5;

    /// <summary>
    /// Encodes a column's CHECK expression and locale name.
    /// </summary>
    /// <param name="checkExpression">The column-level CHECK expression, or <see langword="null"/> for none.</param>
    /// <param name="localeName">The locale name of a LOCALE collation, or <see langword="null"/> for none.</param>
    /// <returns>The payload, or an empty array when the column carries neither.</returns>
    internal static byte[] Encode(string? checkExpression, string? localeName)
    {
        if (string.IsNullOrEmpty(checkExpression) && string.IsNullOrEmpty(localeName))
        {
            return [];
        }

        using var buffer = new MemoryStream();
        Write(buffer, KindCheck, checkExpression);
        Write(buffer, KindLocale, localeName);
        return buffer.ToArray();
    }

    /// <summary>
    /// Decodes a payload written by <see cref="Encode"/>. An unknown kind is skipped, and a truncated record ends the
    /// parse rather than raising: a schema tail this build cannot fully read must not make the table unreadable.
    /// </summary>
    /// <param name="payload">The column's schema tail.</param>
    /// <param name="checkExpression">The column-level CHECK expression, when one was persisted.</param>
    /// <param name="localeName">The locale name, when one was persisted.</param>
    internal static void Decode(ReadOnlySpan<byte> payload, out string? checkExpression, out string? localeName)
    {
        checkExpression = null;
        localeName = null;

        var offset = 0;
        while (offset + HeaderSize <= payload.Length)
        {
            var kind = payload[offset];
            var length = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 1, 4));
            offset += HeaderSize;

            if (length < 0 || offset + length > payload.Length)
            {
                return;
            }

            var body = payload.Slice(offset, length);
            offset += length;

            switch (kind)
            {
                case KindCheck:
                    checkExpression = NonEmpty(Encoding.UTF8.GetString(body));
                    break;

                case KindLocale:
                    localeName = NonEmpty(Encoding.UTF8.GetString(body));
                    break;

                default:
                    // A kind written by a newer engine: skip it, keep reading the ones this build knows.
                    break;
            }
        }
    }

    private static void Write(Stream buffer, byte kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var body = Encoding.UTF8.GetBytes(value);
        Span<byte> header = stackalloc byte[HeaderSize];
        header[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], body.Length);
        buffer.Write(header);
        buffer.Write(body);
    }

    private static string? NonEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
