// <copyright file="CryptoPolicy.Validation.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <content>Policy validation: fail-closed checks for reads, writes and revoked suites.</content>
public sealed partial record CryptoPolicy
{
    /// <summary>Validates that a database protected by <paramref name="suite"/> may be read under this policy.</summary>
    /// <param name="suite">The AEAD suite found in the database.</param>
    /// <param name="path">The database path, for actionable errors.</param>
    /// <param name="migration">Whether this is an explicit migration open (allows a revoked suite when configured).</param>
    /// <exception cref="UnknownCryptoSuiteException">The suite is not in the closed registry.</exception>
    /// <exception cref="RevokedCryptoSuiteException">The suite is revoked and migration is not allowed.</exception>
    /// <exception cref="UnsupportedCryptoSuiteException">The suite is not allowed or not supported.</exception>
    public void ValidateRead(AeadSuiteId suite, string? path = null, bool migration = false)
    {
        if (!CryptoSuiteRegistry.IsKnownAead(suite))
        {
            throw new UnknownCryptoSuiteException("AEAD", (int)suite);
        }

        if (RevokedSuites.Contains(suite) && !(migration && AllowRevokedForMigration))
        {
            throw new RevokedCryptoSuiteException(path, suite);
        }

        if (!AllowedReadSuites.Contains(suite))
        {
            throw new UnsupportedCryptoSuiteException(
                "AEAD",
                (int)suite,
                "not allowed by CryptoPolicy.AllowedReadSuites.",
                path);
        }

        EnsureSupported(suite, path);
    }

    /// <summary>Validates that new (or migrated) data may be written with <paramref name="suite"/>.</summary>
    /// <param name="suite">The AEAD suite to write with.</param>
    /// <param name="path">The database path, for actionable errors.</param>
    /// <exception cref="RevokedCryptoSuiteException">The suite is revoked.</exception>
    /// <exception cref="UnsupportedCryptoSuiteException">The suite is not the configured write suite or not supported.</exception>
    public void ValidateWrite(AeadSuiteId suite, string? path = null)
    {
        if (!CryptoSuiteRegistry.IsKnownAead(suite))
        {
            throw new UnknownCryptoSuiteException("AEAD", (int)suite);
        }

        if (RevokedSuites.Contains(suite))
        {
            throw new RevokedCryptoSuiteException(path, suite);
        }

        if (suite != WriteSuite)
        {
            throw new UnsupportedCryptoSuiteException(
                "AEAD",
                (int)suite,
                $"the policy writes {WriteSuite}, not {suite}.",
                path);
        }

        EnsureSupported(suite, path);
    }

    private static void EnsureSupported(AeadSuiteId suite, string? path)
    {
        if (!CryptoSuiteRegistry.TryGetAead(suite, out var resolved) || resolved is null || !resolved.IsSupported)
        {
            throw new UnsupportedCryptoSuiteException(
                "AEAD",
                (int)suite,
                "the platform crypto provider does not support it.",
                path);
        }
    }
}
