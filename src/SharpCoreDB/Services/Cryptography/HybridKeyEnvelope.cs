// <copyright file="HybridKeyEnvelope.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Buffers.Binary;
using System.Security.Cryptography;

/// <summary>Length-prefixed envelope and HKDF helpers of the hybrid ML-KEM-768 + ECDH P-256 key wrap (issue #767).</summary>
internal static class HybridKeyEnvelope
{
    private const int HeaderSize = 4;
    private static ReadOnlySpan<byte> HybridInfo => "scdb-hybrid-wrap-v1"u8;

    internal static bool EcdhSupported { get; } = ProbeEcdh();

    internal static void GenerateRecipientKeyPair(out byte[] publicKey, out byte[] privateKey)
    {
        using var kem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        var kemPublic = kem.ExportEncapsulationKey();
        var kemPrivate = kem.ExportDecapsulationKey();
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        publicKey = Pack(kemPublic, ecdh.ExportSubjectPublicKeyInfo());
        privateKey = Pack(kemPrivate, ecdh.ExportPkcs8PrivateKey());
    }

    internal static byte[] CombineSecrets(byte[] mlKemSecret, byte[] ecdhSecret)
    {
        var combined = new byte[mlKemSecret.Length + ecdhSecret.Length];
        mlKemSecret.CopyTo(combined, 0);
        ecdhSecret.CopyTo(combined, mlKemSecret.Length);
        var kek = new byte[Constants.CryptoConstants.AES_KEY_SIZE];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, combined, kek, ReadOnlySpan<byte>.Empty, HybridInfo);
        CryptographicOperations.ZeroMemory(combined);
        return kek;
    }

    internal static byte[] BuildWrapAad(ReadOnlySpan<byte> associatedData, byte[] kemCiphertext, byte[] ephemeralPublic)
    {
        var aad = new byte[associatedData.Length + kemCiphertext.Length + ephemeralPublic.Length + (3 * HeaderSize)];
        var offset = WriteChunk(associatedData, aad, 0);
        offset = WriteChunk(kemCiphertext, aad, offset);
        WriteChunk(ephemeralPublic, aad, offset);
        return aad;
    }

    internal static byte[] Pack(params byte[][] parts)
    {
        var size = 0;
        foreach (var part in parts)
        {
            size += HeaderSize + part.Length;
        }

        var result = new byte[size];
        var offset = 0;
        foreach (var part in parts)
        {
            offset = WriteChunk(part, result, offset);
        }

        return result;
    }

    internal static bool TryUnpack2(ReadOnlySpan<byte> source, out byte[] first, out byte[] second)
    {
        second = [];
        if (!TryRead(source, 0, out first, out var cursor))
        {
            return false;
        }

        return TryRead(source, cursor, out second, out var end) && end == source.Length;
    }

    internal static bool TryUnpack3(ReadOnlySpan<byte> source, out byte[] first, out byte[] second, out byte[] third)
    {
        second = [];
        third = [];
        if (!TryRead(source, 0, out first, out var cursor))
        {
            return false;
        }

        if (!TryRead(source, cursor, out second, out var afterSecond))
        {
            return false;
        }

        if (!TryRead(source, afterSecond, out third, out var end))
        {
            return false;
        }

        return end == source.Length;
    }

    private static int WriteChunk(ReadOnlySpan<byte> chunk, Span<byte> destination, int offset)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination[offset..], (uint)chunk.Length);
        chunk.CopyTo(destination[(offset + HeaderSize)..]);
        return offset + HeaderSize + chunk.Length;
    }

    private static bool TryRead(ReadOnlySpan<byte> source, int offset, out byte[] chunk, out int next)
    {
        chunk = [];
        next = offset;
        if (offset + HeaderSize > source.Length)
        {
            return false;
        }

        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(source[offset..]);
        if (length < 0 || offset + HeaderSize + length > source.Length)
        {
            return false;
        }

        chunk = source.Slice(offset + HeaderSize, length).ToArray();
        next = offset + HeaderSize + length;
        return true;
    }

    private static bool ProbeEcdh()
    {
        try
        {
            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException)
        {
            return false;
        }
    }
}
