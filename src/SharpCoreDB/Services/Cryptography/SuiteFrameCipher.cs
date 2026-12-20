// <copyright file="SuiteFrameCipher.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;

/// <summary>
/// Agile v3 content cipher (issue #767): dispatches through the bootstrap's AEAD suite. The frame keeps the
/// suite-defined overhead (nonce + ciphertext + tag); the AAD binds the v3 domain tag, format version, suite
/// id, key id, the per-file id and the call-site context, so swapped files, regions or metadata fail closed.
/// </summary>
internal sealed partial class SuiteFrameCipher : IScdbContentCipher
{
    private const int NoncePrefixSize = 8;
    private const int MaxStackNonceSize = 16;
    private static ReadOnlySpan<byte> AadDomain => "SCDB3FRM"u8;

    private readonly IAeadSuite _suite;
    private readonly byte[] _key;
    private readonly byte[] _fileId;
    private readonly ushort _formatVersion;
    private readonly ushort _keyId;
    private readonly ConcurrentDictionary<int, IAeadCipher> _ciphers = new();
    private readonly byte[] _noncePrefix = CreatePrefix();
    private long _counter;

    internal SuiteFrameCipher(
        AeadSuiteId suiteId,
        ReadOnlySpan<byte> dek,
        ReadOnlySpan<byte> fileId,
        ushort formatVersion,
        ushort keyId)
    {
        _suite = CryptoSuiteRegistry.RequireAead(suiteId);
        if (_suite.NonceSize > MaxStackNonceSize)
        {
            throw new UnsupportedCryptoSuiteException(
                "AEAD", (int)suiteId, $"nonce size {_suite.NonceSize} exceeds {MaxStackNonceSize}.");
        }

        if (fileId.Length != CryptoBootstrap.FileIdSize)
        {
            throw new ArgumentException($"The file id must be {CryptoBootstrap.FileIdSize} bytes.", nameof(fileId));
        }

        _key = dek.ToArray();
        _fileId = fileId.ToArray();
        _formatVersion = formatVersion;
        _keyId = keyId;
    }

    public byte[] Encrypt(byte[] data, ReadOnlySpan<byte> associatedData)
    {
        var result = new byte[_suite.MaxOverhead + data.Length];
        var nonce = result.AsSpan(0, _suite.NonceSize);
        BuildNonce(nonce);
        var aad = BuildAad(associatedData);
        GetCipher().Encrypt(
            nonce,
            data,
            result.AsSpan(_suite.NonceSize, data.Length),
            result.AsSpan(_suite.NonceSize + data.Length, _suite.TagSize),
            aad);
        return result;
    }

    public byte[] Decrypt(byte[] data, ReadOnlySpan<byte> associatedData)
    {
        var cipherLength = data.Length - _suite.MaxOverhead;
        if (cipherLength < 0)
        {
            throw new ArgumentException("Invalid encrypted data length", nameof(data));
        }

        var plaintext = new byte[cipherLength];
        GetCipher().Decrypt(
            data.AsSpan(0, _suite.NonceSize),
            data.AsSpan(_suite.NonceSize, cipherLength),
            data.AsSpan(_suite.NonceSize + cipherLength, _suite.TagSize),
            plaintext,
            BuildAad(associatedData));
        return plaintext;
    }

    private IAeadCipher GetCipher()
    {
        var threadId = Environment.CurrentManagedThreadId;
        if (_ciphers.TryGetValue(threadId, out var cached))
        {
            return cached;
        }

        var created = _suite.CreateCipher(_key);
        var stored = _ciphers.GetOrAdd(threadId, created);
        if (!ReferenceEquals(stored, created))
        {
            created.Dispose();
        }

        return stored;
    }

    private byte[] BuildAad(ReadOnlySpan<byte> associatedData)
    {
        const int fixedSize = 8 + 2 + 1 + 2 + CryptoBootstrap.FileIdSize;
        var aad = new byte[fixedSize + associatedData.Length];
        AadDomain.CopyTo(aad);
        BinaryPrimitives.WriteUInt16LittleEndian(aad.AsSpan(8, 2), _formatVersion);
        aad[10] = (byte)_suite.Id;
        BinaryPrimitives.WriteUInt16LittleEndian(aad.AsSpan(11, 2), _keyId);
        _fileId.CopyTo(aad, 13);
        associatedData.CopyTo(aad.AsSpan(fixedSize));
        return aad;
    }

    private void BuildNonce(Span<byte> nonce)
    {
        var count = Interlocked.Increment(ref _counter);
        if (count >= Constants.CryptoConstants.MAX_GCM_OPERATIONS)
        {
            throw new InvalidOperationException(
                $"Encryption limit reached ({count} operations). Rotate the data key to prevent nonce reuse.");
        }

        _noncePrefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[NoncePrefixSize..], (uint)count);
    }

    private static byte[] CreatePrefix()
    {
        var prefix = new byte[NoncePrefixSize];
        RandomNumberGenerator.Fill(prefix);
        return prefix;
    }
}
