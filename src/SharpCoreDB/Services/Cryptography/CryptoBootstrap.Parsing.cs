// <copyright file="CryptoBootstrap.Parsing.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

/// <content>Parsing and validation of the crypto bootstrap record.</content>
public sealed partial record CryptoBootstrap
{
    /// <summary>Parses and authenticates a serialized bootstrap.</summary>
    /// <param name="data">The serialized bytes.</param>
    /// <returns>The parsed bootstrap.</returns>
    /// <exception cref="InvalidDataException">The bytes are not a valid bootstrap.</exception>
    public static CryptoBootstrap Parse(ReadOnlySpan<byte> data)
    {
        if (!TryParse(data, out var bootstrap))
        {
            throw new InvalidDataException("The crypto bootstrap is invalid or failed its integrity check.");
        }

        return bootstrap!;
    }

    /// <summary>Tries to parse and authenticate a serialized bootstrap.</summary>
    /// <param name="data">The serialized bytes.</param>
    /// <param name="bootstrap">The parsed bootstrap when valid.</param>
    /// <returns><see langword="true"/> when the bootstrap is valid.</returns>
    public static bool TryParse(ReadOnlySpan<byte> data, out CryptoBootstrap? bootstrap)
    {
        bootstrap = null;
        if (data.Length < CoreSize + ChecksumSize || data.Length > MaxSerializedSize)
        {
            return false;
        }

        if (!data[..MagicSize].SequenceEqual(Magic))
        {
            return false;
        }

        var body = data[..^ChecksumSize];
        Span<byte> checksum = stackalloc byte[ChecksumSize];
        SHA256.HashData(body, checksum);
        if (!CryptographicOperations.FixedTimeEquals(checksum, data[^ChecksumSize..]))
        {
            return false;
        }

        if (!TryReadCore(body, out var core) || core.WrapCount > 1024)
        {
            return false;
        }

        var wraps = new List<CryptoWrapEntry>(core.WrapCount);
        var offset = CoreSize;
        for (var i = 0; i < core.WrapCount; i++)
        {
            if (!TryReadWrap(body, ref offset, out var wrap))
            {
                return false;
            }

            wraps.Add(wrap!);
        }

        if (offset != body.Length)
        {
            return false;
        }

        bootstrap = new CryptoBootstrap
        {
            FormatVersion = core.FormatVersion,
            FileId = core.FileId,
            AeadSuite = core.AeadSuite,
            KdfSuite = core.KdfSuite,
            KeyId = core.KeyId,
            KeyMaterialKind = core.KeyMaterial,
            Wraps = wraps,
        };
        return true;
    }

    private void ValidateShape()
    {
        if (FileId.Length != FileIdSize)
        {
            throw new InvalidDataException($"The crypto bootstrap file id must be {FileIdSize} bytes.");
        }

        if (Wraps.Count > 1024)
        {
            throw new InvalidDataException("The crypto bootstrap holds too many wraps.");
        }

        foreach (var wrap in Wraps)
        {
            if (wrap.Salt.Length > ushort.MaxValue || wrap.WrappedKey.Length > ushort.MaxValue ||
                Encoding.UTF8.GetByteCount(wrap.Recipient) > ushort.MaxValue)
            {
                throw new InvalidDataException("A crypto bootstrap wrap field exceeds the record limit.");
            }
        }
    }

    private void WriteCore(Span<byte> destination)
    {
        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[4..], CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], FormatVersion);
        FileId.CopyTo(destination[8..]);
        destination[24] = (byte)AeadSuite;
        destination[25] = (byte)KdfSuite;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[26..], KeyId);
        destination[28] = KeyMaterialKind;
        destination[29] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[30..], (ushort)Wraps.Count);
    }
}
