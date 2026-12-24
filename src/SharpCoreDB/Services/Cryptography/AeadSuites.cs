// <copyright file="AeadSuites.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;
using SharpCoreDB.Constants;

internal abstract class AeadCipherBase(ReadOnlySpan<byte> key) : IAeadCipher
{
    protected byte[] Key { get; } = key.ToArray();

    public abstract void Encrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> associatedData = default);

    public abstract void Decrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCore();
        }

        CryptographicOperations.ZeroMemory(Key);
    }

    protected abstract void DisposeCore();
}

/// <summary>
/// AES-256-GCM suite (identifier 1): the legacy SharpCoreDB AEAD with a 12-byte nonce and a 16-byte tag.
/// The legacy frame <c>[nonce(12)][cipher][tag(16)]</c> is defined in terms of this suite's sizes.
/// </summary>
public sealed class Aes256GcmV1Suite : IAeadSuite
{
    /// <summary>Nonce size in bytes (96 bits, NIST SP 800-38D).</summary>
    public const int NonceBytes = CryptoConstants.GCM_NONCE_SIZE;

    /// <summary>Authentication-tag size in bytes (128 bits).</summary>
    public const int TagBytes = CryptoConstants.GCM_TAG_SIZE;

    /// <summary>Per-frame overhead in bytes (nonce + tag).</summary>
    public const int OverheadBytes = NonceBytes + TagBytes;

    /// <summary>Gets the singleton suite instance.</summary>
    public static Aes256GcmV1Suite Instance { get; } = new();

    private Aes256GcmV1Suite()
    {
    }

    /// <inheritdoc />
    public AeadSuiteId Id => AeadSuiteId.Aes256GcmV1;

    /// <inheritdoc />
    public int NonceSize => NonceBytes;

    /// <inheritdoc />
    public int TagSize => TagBytes;

    /// <inheritdoc />
    public int MaxOverhead => OverheadBytes;

    /// <inheritdoc />
    public bool IsSupported => AesGcm.IsSupported;

    /// <inheritdoc />
    public IAeadCipher CreateCipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != CryptoConstants.AES_KEY_SIZE)
        {
            throw new ArgumentException(
                $"AES-256-GCM requires a {CryptoConstants.AES_KEY_SIZE}-byte key; got {key.Length}.", nameof(key));
        }

        return new AesGcmCipher(key, TagBytes);
    }

    private sealed class AesGcmCipher : AeadCipherBase
    {
        private readonly AesGcm _cipher;

        public AesGcmCipher(ReadOnlySpan<byte> key, int tagSize)
            : base(key)
        {
            _cipher = new AesGcm(Key, tagSize);
        }

        public override void Encrypt(
            ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag,
            ReadOnlySpan<byte> associatedData = default) =>
            _cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        public override void Decrypt(
            ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext,
            ReadOnlySpan<byte> associatedData = default) =>
            _cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);

        protected override void DisposeCore() => _cipher.Dispose();
    }
}

/// <summary>
/// ChaCha20-Poly1305 suite (identifier 2, RFC 8439): the second built-in AEAD, used for the suite-swap path.
/// </summary>
public sealed class ChaCha20Poly1305V1Suite : IAeadSuite
{
    /// <summary>Nonce size in bytes (96 bits per RFC 8439).</summary>
    public const int NonceBytes = 12;

    /// <summary>Authentication-tag size in bytes (128 bits).</summary>
    public const int TagBytes = 16;

    /// <summary>Per-frame overhead in bytes (nonce + tag).</summary>
    public const int OverheadBytes = NonceBytes + TagBytes;

    /// <summary>Gets the singleton suite instance.</summary>
    public static ChaCha20Poly1305V1Suite Instance { get; } = new();

    private ChaCha20Poly1305V1Suite()
    {
    }

    /// <inheritdoc />
    public AeadSuiteId Id => AeadSuiteId.ChaCha20Poly1305V1;

    /// <inheritdoc />
    public int NonceSize => NonceBytes;

    /// <inheritdoc />
    public int TagSize => TagBytes;

    /// <inheritdoc />
    public int MaxOverhead => OverheadBytes;

    /// <inheritdoc />
    public bool IsSupported => ChaCha20Poly1305.IsSupported;

    /// <inheritdoc />
    public IAeadCipher CreateCipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != CryptoConstants.AES_KEY_SIZE)
        {
            throw new ArgumentException(
                $"ChaCha20-Poly1305 requires a {CryptoConstants.AES_KEY_SIZE}-byte key; got {key.Length}.", nameof(key));
        }

        return new ChaChaCipher(key);
    }

    private sealed class ChaChaCipher : AeadCipherBase
    {
        private readonly ChaCha20Poly1305 _cipher;

        public ChaChaCipher(ReadOnlySpan<byte> key)
            : base(key)
        {
            _cipher = new ChaCha20Poly1305(Key);
        }

        public override void Encrypt(
            ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag,
            ReadOnlySpan<byte> associatedData = default) =>
            _cipher.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        public override void Decrypt(
            ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext,
            ReadOnlySpan<byte> associatedData = default) =>
            _cipher.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);

        protected override void DisposeCore() => _cipher.Dispose();
    }
}