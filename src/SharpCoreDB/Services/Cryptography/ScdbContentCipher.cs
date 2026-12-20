// <copyright file="ScdbContentCipher.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>
/// The single-file content cipher boundary (issue #767): encrypts/decrypts blocks and fixed-size regions under
/// the file's AEAD scheme. The legacy v2 implementation is AES-256-GCM without AAD; the v3 implementation
/// dispatches through the bootstrap's suite and binds the file id, suite id, key id and context into the AAD.
/// </summary>
internal interface IScdbContentCipher : IDisposable
{
    /// <summary>Encrypts <paramref name="data"/> and returns the AEAD frame.</summary>
    /// <param name="data">The plaintext.</param>
    /// <param name="associatedData">Context bound into the AAD by v3 (ignored by the legacy v2 layout).</param>
    /// <returns>The encrypted frame.</returns>
    byte[] Encrypt(byte[] data, ReadOnlySpan<byte> associatedData);

    /// <summary>Decrypts an AEAD frame produced by <see cref="Encrypt"/>.</summary>
    /// <param name="data">The encrypted frame.</param>
    /// <param name="associatedData">Context bound into the AAD by v3 (ignored by the legacy v2 layout).</param>
    /// <returns>The plaintext.</returns>
    byte[] Decrypt(byte[] data, ReadOnlySpan<byte> associatedData);

    /// <summary>Encrypts a fixed-size region buffer in place (buffer includes the suite overhead).</summary>
    /// <param name="page">The buffer.</param>
    /// <param name="associatedData">Context bound into the AAD by v3.</param>
    void EncryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData);

    /// <summary>Decrypts a fixed-size region buffer in place.</summary>
    /// <param name="page">The buffer.</param>
    /// <param name="associatedData">Context bound into the AAD by v3.</param>
    void DecryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData);
}

/// <summary>Legacy v2 content cipher: AES-256-GCM frames without AAD (byte-identical to previous releases).</summary>
internal sealed class LegacyAesGcmContentCipher : IScdbContentCipher
{
    private readonly AesGcmEncryption _inner;

    internal LegacyAesGcmContentCipher(byte[] dek)
    {
        _inner = new AesGcmEncryption(dek);
    }

    public byte[] Encrypt(byte[] data, ReadOnlySpan<byte> associatedData)
    {
        _ = associatedData;
        return _inner.Encrypt(data);
    }

    public byte[] Decrypt(byte[] data, ReadOnlySpan<byte> associatedData)
    {
        _ = associatedData;
        return _inner.Decrypt(data);
    }

    public void EncryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData)
    {
        _ = associatedData;
        _inner.EncryptPage(page);
    }

    public void DecryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData)
    {
        _ = associatedData;
        _inner.DecryptPage(page);
    }

    public void Dispose() => _inner.Dispose();
}
