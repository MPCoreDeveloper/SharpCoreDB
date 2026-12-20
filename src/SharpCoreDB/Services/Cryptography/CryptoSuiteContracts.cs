// <copyright file="CryptoSuiteContracts.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>A key-wrapping suite from the closed registry (issue #767).</summary>
public interface IKeyWrapSuite
{
    /// <summary>Gets the closed numeric identifier of the suite.</summary>
    KeyWrapSuiteId Id { get; }

    /// <summary>Gets a value indicating whether the platform supports this suite.</summary>
    bool IsSupported { get; }

    /// <summary>Wraps (encrypts) a data-encryption key.</summary>
    /// <param name="keyEncryptionKey">The key-encryption key.</param>
    /// <param name="dataEncryptionKey">The key to wrap.</param>
    /// <param name="associatedData">Optional authenticated context.</param>
    /// <returns>The wrapped-key blob.</returns>
    byte[] Wrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> dataEncryptionKey,
        ReadOnlySpan<byte> associatedData = default);

    /// <summary>Unwraps a wrapped data-encryption key; fails closed when authentication fails.</summary>
    /// <param name="keyEncryptionKey">The key-encryption key.</param>
    /// <param name="wrapped">The wrapped-key blob.</param>
    /// <param name="associatedData">Optional authenticated context.</param>
    /// <returns>The unwrapped data-encryption key.</returns>
    byte[] Unwrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> wrapped,
        ReadOnlySpan<byte> associatedData = default);
}

/// <summary>A signature suite from the closed registry (issue #767).</summary>
public interface ISignatureSuite
{
    /// <summary>Gets the closed numeric identifier of the suite.</summary>
    SignatureSuiteId Id { get; }

    /// <summary>Gets a value indicating whether the platform supports this suite.</summary>
    bool IsSupported { get; }

    /// <summary>Signs <paramref name="data"/> with <paramref name="privateKey"/>.</summary>
    /// <param name="privateKey">The encoded private key (suite-defined format).</param>
    /// <param name="data">The data to sign.</param>
    /// <returns>The signature bytes.</returns>
    byte[] Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> data);

    /// <summary>Verifies <paramref name="signature"/> over <paramref name="data"/>.</summary>
    /// <param name="publicKey">The encoded public key (suite-defined format).</param>
    /// <param name="data">The signed data.</param>
    /// <param name="signature">The signature bytes.</param>
    /// <returns><see langword="true"/> when the signature is valid.</returns>
    bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature);
}

/// <summary>A hash suite from the closed registry (issue #767).</summary>
public interface IHashSuite
{
    /// <summary>Gets the closed numeric identifier of the suite.</summary>
    HashSuiteId Id { get; }

    /// <summary>Gets the hash size in bytes.</summary>
    int HashSizeBytes { get; }

    /// <summary>Computes the hash of <paramref name="data"/>.</summary>
    /// <param name="data">The data to hash.</param>
    /// <returns>The hash bytes.</returns>
    byte[] ComputeHash(ReadOnlySpan<byte> data);

    /// <summary>Computes the hash of <paramref name="data"/> into <paramref name="destination"/>.</summary>
    /// <param name="data">The data to hash.</param>
    /// <param name="destination">The destination buffer (at least <see cref="HashSizeBytes"/> long).</param>
    /// <returns>The number of bytes written.</returns>
    int ComputeHash(ReadOnlySpan<byte> data, Span<byte> destination);
}
