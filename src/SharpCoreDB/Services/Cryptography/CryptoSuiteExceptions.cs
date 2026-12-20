// <copyright file="CryptoSuiteExceptions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

/// <summary>Base exception for cryptographic-agility failures (issue #767).</summary>
public class CryptoAgilityException : CryptographicException
{
    /// <summary>Initializes a new instance of the <see cref="CryptoAgilityException"/> class.</summary>
    /// <param name="message">The actionable error message.</param>
    public CryptoAgilityException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CryptoAgilityException"/> class.</summary>
    /// <param name="message">The actionable error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public CryptoAgilityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The crypto metadata names a suite identifier that is not in the closed registry. Fails closed: an unknown
/// identifier is never resolved by name or loaded dynamically.
/// </summary>
public sealed class UnknownCryptoSuiteException : CryptoAgilityException
{
    /// <summary>Initializes a new instance of the <see cref="UnknownCryptoSuiteException"/> class.</summary>
    /// <param name="suiteKind">The kind of suite (AEAD, KDF, key wrap, signature or hash).</param>
    /// <param name="suiteId">The unknown numeric identifier.</param>
    public UnknownCryptoSuiteException(string suiteKind, int suiteId)
        : base($"Unknown {suiteKind} crypto suite id {suiteId}: the suite is not part of the closed registry.")
    {
        SuiteKind = suiteKind;
        SuiteId = suiteId;
    }

    /// <summary>Gets the kind of suite that was requested.</summary>
    public string SuiteKind { get; }

    /// <summary>Gets the unknown numeric identifier.</summary>
    public int SuiteId { get; }
}

/// <summary>
/// A known suite is not allowed by the active policy or is not supported by the platform provider.
/// </summary>
public sealed class UnsupportedCryptoSuiteException : CryptoAgilityException
{
    /// <summary>Initializes a new instance of the <see cref="UnsupportedCryptoSuiteException"/> class.</summary>
    /// <param name="suiteKind">The kind of suite.</param>
    /// <param name="suiteId">The numeric identifier.</param>
    /// <param name="reason">The reason the suite cannot be used.</param>
    /// <param name="path">The database path, when known.</param>
    public UnsupportedCryptoSuiteException(string suiteKind, int suiteId, string reason, string? path = null)
        : base(BuildMessage(suiteKind, suiteId, reason, path))
    {
        SuiteKind = suiteKind;
        SuiteId = suiteId;
        Path = path;
    }

    /// <summary>Gets the kind of suite.</summary>
    public string SuiteKind { get; }

    /// <summary>Gets the numeric identifier of the suite.</summary>
    public int SuiteId { get; }

    /// <summary>Gets the database path, when known.</summary>
    public string? Path { get; }

    private static string BuildMessage(string suiteKind, int suiteId, string reason, string? path) =>
        string.IsNullOrEmpty(path)
            ? $"The {suiteKind} crypto suite {suiteId} is not usable: {reason}"
            : $"The {suiteKind} crypto suite {suiteId} is not usable for '{path}': {reason}";
}

/// <summary>
/// The database is protected by a suite that policy revoked (for example after a simulated algorithm break).
/// Normal opens fail closed; only an explicit <c>AllowRevokedForMigration</c> policy can open the file to
/// migrate it to a replacement suite.
/// </summary>
public sealed class RevokedCryptoSuiteException : CryptoAgilityException
{
    /// <summary>Initializes a new instance of the <see cref="RevokedCryptoSuiteException"/> class.</summary>
    /// <param name="path">The database path, when known.</param>
    /// <param name="suite">The revoked AEAD suite.</param>
    public RevokedCryptoSuiteException(string? path, AeadSuiteId suite)
        : base(BuildMessage(path, suite))
    {
        Path = path;
        Suite = suite;
    }

    /// <summary>Gets the database path, when known.</summary>
    public string? Path { get; }

    /// <summary>Gets the revoked AEAD suite.</summary>
    public AeadSuiteId Suite { get; }

    private static string BuildMessage(string? path, AeadSuiteId suite) =>
        $"The database{(string.IsNullOrEmpty(path) ? string.Empty : $" '{path}'")} uses revoked crypto suite " +
        $"{suite} ({suite}): it is no longer considered safe. Migrate it with UpgradeCryptoSuiteAsync to an allowed " +
        "suite (or set AllowRevokedForMigration on an admin policy for the migration open only).";
}
