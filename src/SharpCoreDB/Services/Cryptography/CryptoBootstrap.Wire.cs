// <copyright file="CryptoBootstrap.Wire.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Buffers.Binary;
using System.Text;

/// <content>Low-level TLV helpers of the crypto bootstrap record.</content>
public sealed partial record CryptoBootstrap
{
    private static void WriteWrap(List<byte> body, CryptoWrapEntry wrap, bool includeWrappedKey)
    {
        body.Add((byte)wrap.WrapSuite);
        body.Add((byte)wrap.KdfSuite);
        AddUInt32(body, (uint)wrap.Iterations);
        AddUInt16(body, (ushort)wrap.Salt.Length);
        body.AddRange(wrap.Salt);
        if (includeWrappedKey)
        {
            AddUInt16(body, (ushort)wrap.WrappedKey.Length);
            body.AddRange(wrap.WrappedKey);
        }

        var recipient = Encoding.UTF8.GetBytes(wrap.Recipient);
        AddUInt16(body, (ushort)recipient.Length);
        body.AddRange(recipient);
    }

    private static void AddUInt16(List<byte> buffer, ushort value)
    {
        buffer.Add((byte)(value & 0xFF));
        buffer.Add((byte)(value >> 8));
    }

    private static void AddUInt32(List<byte> buffer, uint value)
    {
        buffer.Add((byte)(value & 0xFF));
        buffer.Add((byte)((value >> 8) & 0xFF));
        buffer.Add((byte)((value >> 16) & 0xFF));
        buffer.Add((byte)((value >> 24) & 0xFF));
    }

    private static bool TryReadCore(ReadOnlySpan<byte> body, out CoreFields core)
    {
        core = default;
        if (BinaryPrimitives.ReadUInt16LittleEndian(body[4..]) != CurrentVersion)
        {
            return false;
        }

        core = new CoreFields(
            BinaryPrimitives.ReadUInt16LittleEndian(body[6..]),
            body.Slice(8, FileIdSize).ToArray(),
            (AeadSuiteId)body[24],
            (KdfSuiteId)body[25],
            BinaryPrimitives.ReadUInt16LittleEndian(body[26..]),
            body[28],
            BinaryPrimitives.ReadUInt16LittleEndian(body[30..]));
        return true;
    }

    private static bool TryReadWrap(ReadOnlySpan<byte> body, ref int offset, out CryptoWrapEntry? wrap)
    {
        wrap = null;
        if (offset + 8 > body.Length)
        {
            return false;
        }

        var wrapSuite = (KeyWrapSuiteId)body[offset];
        var kdf = (KdfSuiteId)body[offset + 1];
        var iterations = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[(offset + 2)..]);
        var saltLength = BinaryPrimitives.ReadUInt16LittleEndian(body[(offset + 6)..]);
        offset += 8;
        if (!TryTake(body, ref offset, saltLength, out var salt) || offset + 2 > body.Length)
        {
            return false;
        }

        var wrappedLength = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]);
        offset += 2;
        if (!TryTake(body, ref offset, wrappedLength, out var wrapped) || offset + 2 > body.Length)
        {
            return false;
        }

        var recipientLength = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]);
        offset += 2;
        if (!TryTake(body, ref offset, recipientLength, out var recipient))
        {
            return false;
        }

        wrap = new CryptoWrapEntry
        {
            WrapSuite = wrapSuite,
            KdfSuite = kdf,
            Iterations = iterations,
            Salt = salt,
            WrappedKey = wrapped,
            Recipient = Encoding.UTF8.GetString(recipient),
        };
        return true;
    }

    private static bool TryTake(ReadOnlySpan<byte> body, ref int offset, int length, out byte[] value)
    {
        value = [];
        if (length < 0 || offset + length > body.Length)
        {
            return false;
        }

        value = body.Slice(offset, length).ToArray();
        offset += length;
        return true;
    }

    private readonly record struct CoreFields(
        ushort FormatVersion,
        byte[] FileId,
        AeadSuiteId AeadSuite,
        KdfSuiteId KdfSuite,
        ushort KeyId,
        byte KeyMaterial,
        ushort WrapCount);
}
