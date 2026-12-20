// <copyright file="KeyWrapSuites.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;
using SharpCoreDB.Constants;

/// <summary>
/// AES-256-GCM key wrap suite (identifier 1): wrapped key layout <c>[nonce(12)][wrapped key][tag(16)]</c>,
/// byte-compatible with the legacy <c>WrappedDek</c> header field.
/// </summary>
public sealed class Aes256GcmWrapV1Suite : IKeyWrapSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static Aes256GcmWrapV1Suite Instance { get; } = new();

    private Aes256GcmWrapV1Suite()
    {
    }

    /// <inheritdoc />
    public KeyWrapSuiteId Id => KeyWrapSuiteId.Aes256GcmWrapV1;

    /// <inheritdoc />
    public bool IsSupported => AesGcm.IsSupported;

    /// <inheritdoc />
    public byte[] Wrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> dataEncryptionKey,
        ReadOnlySpan<byte> associatedData = default)
    {
        if (keyEncryptionKey.Length != CryptoConstants.AES_KEY_SIZE)
        {
            throw new ArgumentException(
                $"AES key wrap requires a {CryptoConstants.AES_KEY_SIZE}-byte key-encryption key; got {keyEncryptionKey.Length}.",
                nameof(keyEncryptionKey));
        }

        using var cipher = Aes256GcmV1Suite.Instance.CreateCipher(keyEncryptionKey);
        Span<byte> nonce = stackalloc byte[Aes256GcmV1Suite.NonceBytes];
        Span<byte> tag = stackalloc byte[Aes256GcmV1Suite.TagBytes];
        RandomNumberGenerator.Fill(nonce);

        var result = new byte[Aes256GcmV1Suite.NonceBytes + dataEncryptionKey.Length + Aes256GcmV1Suite.TagBytes];
        cipher.Encrypt(
            nonce,
            dataEncryptionKey,
            result.AsSpan(Aes256GcmV1Suite.NonceBytes, dataEncryptionKey.Length),
            tag,
            associatedData);
        nonce.CopyTo(result.AsSpan(0, Aes256GcmV1Suite.NonceBytes));
        tag.CopyTo(result.AsSpan(Aes256GcmV1Suite.NonceBytes + dataEncryptionKey.Length));
        tag.Clear();
        return result;
    }

    /// <inheritdoc />
    public byte[] Unwrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> wrapped,
        ReadOnlySpan<byte> associatedData = default)
    {
        if (keyEncryptionKey.Length != CryptoConstants.AES_KEY_SIZE)
        {
            throw new ArgumentException(
                $"AES key unwrap requires a {CryptoConstants.AES_KEY_SIZE}-byte key-encryption key; got {keyEncryptionKey.Length}.",
                nameof(keyEncryptionKey));
        }

        if (wrapped.Length <= Aes256GcmV1Suite.OverheadBytes)
        {
            throw new ArgumentException("Wrapped key blob is too short.", nameof(wrapped));
        }

        using var cipher = Aes256GcmV1Suite.Instance.CreateCipher(keyEncryptionKey);
        var cipherLength = wrapped.Length - Aes256GcmV1Suite.OverheadBytes;
        var plaintext = new byte[cipherLength];
        cipher.Decrypt(
            wrapped[..Aes256GcmV1Suite.NonceBytes],
            wrapped.Slice(Aes256GcmV1Suite.NonceBytes, cipherLength),
            wrapped[(Aes256GcmV1Suite.NonceBytes + cipherLength)..],
            plaintext,
            associatedData);
        return plaintext;
    }
}
