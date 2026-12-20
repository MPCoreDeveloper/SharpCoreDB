// <copyright file="CryptoEnvelope.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;
using System.Text;
using SharpCoreDB.Constants;

/// <summary>
/// Creates and unwraps password key wraps for a <see cref="CryptoBootstrap"/> (issue #767). The KEK is derived
/// with the wrap's KDF suite and the DEK is wrapped with the wrap's key-wrap suite using the wrap AAD (bootstrap
/// core + public wrap metadata), so a modified suite id, file id or wrap field fails closed.
/// </summary>
public static class CryptoEnvelope
{
    /// <summary>Creates a password wrap of <paramref name="dek"/>.</summary>
    /// <param name="bootstrap">The bootstrap core the wrap belongs to.</param>
    /// <param name="password">The password.</param>
    /// <param name="kdfSuite">The KDF suite.</param>
    /// <param name="iterations">The KDF iteration count.</param>
    /// <param name="dek">The data-encryption key to wrap.</param>
    /// <param name="recipient">Optional recipient label.</param>
    /// <returns>The wrap entry with its wrapped key.</returns>
    public static CryptoWrapEntry CreatePasswordWrap(
        CryptoBootstrap bootstrap,
        string password,
        KdfSuiteId kdfSuite,
        int iterations,
        ReadOnlySpan<byte> dek,
        string recipient = "")
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (dek.Length != CryptoConstants.AES_KEY_SIZE)
        {
            throw new ArgumentException($"The data-encryption key must be {CryptoConstants.AES_KEY_SIZE} bytes.", nameof(dek));
        }

        var salt = RandomNumberGenerator.GetBytes(CryptoConstants.DATABASE_SALT_SIZE);
        var wrap = new CryptoWrapEntry
        {
            WrapSuite = KeyWrapSuiteId.Aes256GcmWrapV1,
            KdfSuite = kdfSuite,
            Iterations = iterations,
            Salt = salt,
            Recipient = recipient,
        };
        var aad = bootstrap.BuildWrapAssociatedData(wrap);
        var kek = DeriveKek(wrap, password);
        try
        {
            var wrapped = CryptoSuiteRegistry.RequireKeyWrap(wrap.WrapSuite).Wrap(kek, dek, aad);
            return wrap with { WrappedKey = wrapped };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>Unwraps a password wrap; throws <see cref="CryptographicException"/> on a wrong password or tamper.</summary>
    /// <param name="bootstrap">The bootstrap the wrap belongs to.</param>
    /// <param name="wrap">The wrap entry.</param>
    /// <param name="password">The password.</param>
    /// <returns>The unwrapped data-encryption key.</returns>
    public static byte[] UnwrapPasswordWrap(CryptoBootstrap bootstrap, CryptoWrapEntry wrap, string password)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(wrap);
        ArgumentException.ThrowIfNullOrEmpty(password);

        var aad = bootstrap.BuildWrapAssociatedData(wrap);
        var kek = DeriveKek(wrap, password);
        try
        {
            return CryptoSuiteRegistry.RequireKeyWrap(wrap.WrapSuite).Unwrap(kek, wrap.WrappedKey, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static byte[] DeriveKek(CryptoWrapEntry wrap, string password)
    {
        var kdf = CryptoSuiteRegistry.RequireKdf(wrap.KdfSuite);
        return kdf.DeriveKey(
            Encoding.UTF8.GetBytes(password),
            wrap.Salt,
            new KdfParameters(wrap.Iterations),
            CryptoConstants.AES_KEY_SIZE);
    }
}
