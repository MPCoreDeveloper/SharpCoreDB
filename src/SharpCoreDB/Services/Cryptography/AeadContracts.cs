// <copyright file="AeadContracts.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using SharpCoreDB.Constants;

/// <summary>
/// One keyed authenticated-encryption handle (one per key and, where the platform requires it, per thread).
/// Implementations must be disposed to release the native key handle.
/// </summary>
public interface IAeadCipher : IDisposable
{
    /// <summary>Encrypts <paramref name="plaintext"/> into <paramref name="ciphertext"/> and writes the tag.</summary>
    /// <param name="nonce">The suite-sized nonce.</param>
    /// <param name="plaintext">The plaintext to encrypt.</param>
    /// <param name="ciphertext">The destination for the ciphertext (same length as the plaintext).</param>
    /// <param name="tag">The destination for the authentication tag.</param>
    /// <param name="associatedData">Optional authenticated (but unencrypted) context.</param>
    void Encrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> associatedData = default);

    /// <summary>Decrypts <paramref name="ciphertext"/> into <paramref name="plaintext"/> and verifies the tag.</summary>
    /// <param name="nonce">The suite-sized nonce.</param>
    /// <param name="ciphertext">The ciphertext to decrypt.</param>
    /// <param name="tag">The authentication tag.</param>
    /// <param name="plaintext">The destination for the plaintext.</param>
    /// <param name="associatedData">Optional authenticated (but unencrypted) context.</param>
    void Decrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default);
}

/// <summary>
/// An authenticated-encryption suite from the closed registry (issue #767): its numeric identifier, fixed
/// nonce/tag sizes and a factory for keyed cipher handles. Storage and format code depends on this contract
/// rather than on a concrete algorithm.
/// </summary>
public interface IAeadSuite
{
    /// <summary>Gets the closed numeric identifier of the suite.</summary>
    AeadSuiteId Id { get; }

    /// <summary>Gets the nonce size in bytes.</summary>
    int NonceSize { get; }

    /// <summary>Gets the authentication-tag size in bytes.</summary>
    int TagSize { get; }

    /// <summary>Gets the maximum per-frame overhead (nonce + tag) in bytes.</summary>
    int MaxOverhead { get; }

    /// <summary>Gets a value indicating whether the platform supports this suite.</summary>
    bool IsSupported { get; }

    /// <summary>Creates a keyed cipher handle for <paramref name="key"/>.</summary>
    /// <param name="key">The encryption key (suite-defined size; 32 bytes for the built-in suites).</param>
    /// <returns>A cipher handle that must be disposed.</returns>
    IAeadCipher CreateCipher(ReadOnlySpan<byte> key);
}

/// <summary>Parameters of a key-derivation invocation.</summary>
/// <param name="Iterations">The work factor for password-based KDFs (ignored by HKDF).</param>
/// <param name="Info">Domain-separation context for HKDF (ignored by PBKDF2).</param>
public readonly record struct KdfParameters(
    int Iterations = CryptoConstants.PBKDF2_ITERATIONS,
    string Info = "")
{
    /// <summary>Validates the work factor against the supported range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The iteration count is outside the supported range.</exception>
    public void Validate()
    {
        if (Iterations < 1000 || Iterations > 10_000_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Iterations),
                $"Iterations must be between 1000 and 10000000. Got: {Iterations}");
        }
    }
}

/// <summary>A key-derivation suite from the closed registry (issue #767).</summary>
public interface IKdfSuite
{
    /// <summary>Gets the closed numeric identifier of the suite.</summary>
    KdfSuiteId Id { get; }

    /// <summary>Gets a value indicating whether the platform supports this suite.</summary>
    bool IsSupported { get; }

    /// <summary>Derives <paramref name="outputLength"/> bytes of key material.</summary>
    /// <param name="inputKeyMaterial">The password bytes or input key material.</param>
    /// <param name="salt">The salt (or HKDF salt).</param>
    /// <param name="parameters">The KDF parameters.</param>
    /// <param name="outputLength">The number of output bytes to derive.</param>
    /// <returns>The derived key material.</returns>
    byte[] DeriveKey(
        ReadOnlySpan<byte> inputKeyMaterial,
        ReadOnlySpan<byte> salt,
        KdfParameters parameters,
        int outputLength);
}
