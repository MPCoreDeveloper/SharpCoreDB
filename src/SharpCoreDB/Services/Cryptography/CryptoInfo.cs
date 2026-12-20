// <copyright file="CryptoInfo.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>Public description of one key wrap of a database (issue #767).</summary>
/// <param name="WrapSuite">The key-wrap suite.</param>
/// <param name="KdfSuite">The KDF suite of a password wrap, when applicable.</param>
/// <param name="Iterations">The KDF iteration count, when applicable.</param>
/// <param name="Recipient">The optional recipient label.</param>
/// <param name="WrappedKeyLength">The wrapped-key length in bytes.</param>
public sealed record CryptoWrapInfo(
    KeyWrapSuiteId WrapSuite,
    KdfSuiteId? KdfSuite,
    int Iterations,
    string? Recipient,
    int WrappedKeyLength);

/// <summary>
/// What protects a database (issue #767): the format version, active AEAD/KDF suites, key id, wraps and the
/// policy's allowed/revoked suites. Returned by <c>GetCryptoInfo()</c> and by the database probe.
/// </summary>
/// <param name="FormatVersion">The single-file format version (2 legacy, 3 agile).</param>
/// <param name="ActiveAead">The active AEAD suite, or null for a plaintext or unknown legacy database.</param>
/// <param name="KdfSuite">The KDF suite, or null for raw-key mode.</param>
/// <param name="KeyId">The data-key id.</param>
/// <param name="Wraps">The key wraps.</param>
/// <param name="IsLegacyEnvelope">True for a legacy v2 header key bundle (PBKDF2 + AES-GCM wrap).</param>
/// <param name="AutoUpgradeOnOpen">Whether the active policy auto-upgrades on read-write open.</param>
/// <param name="AllowedReadSuites">The AEAD suites the policy allows for reading.</param>
/// <param name="RevokedSuites">The AEAD suites the policy revokes.</param>
public sealed record CryptoInfo(
    int FormatVersion,
    AeadSuiteId? ActiveAead,
    KdfSuiteId? KdfSuite,
    ushort KeyId,
    IReadOnlyList<CryptoWrapInfo> Wraps,
    bool IsLegacyEnvelope,
    bool AutoUpgradeOnOpen,
    IReadOnlyList<AeadSuiteId> AllowedReadSuites,
    IReadOnlyList<AeadSuiteId> RevokedSuites)
{
    /// <summary>Creates the info of an agile v3 bootstrap.</summary>
    /// <param name="bootstrap">The parsed bootstrap.</param>
    /// <param name="policy">The active policy.</param>
    /// <returns>The crypto info.</returns>
    public static CryptoInfo FromBootstrap(CryptoBootstrap bootstrap, CryptoPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(policy);
        var wraps = bootstrap.Wraps
            .Select(static wrap => new CryptoWrapInfo(
                wrap.WrapSuite,
                wrap.Salt.Length > 0 ? wrap.KdfSuite : null,
                wrap.Iterations,
                string.IsNullOrEmpty(wrap.Recipient) ? null : wrap.Recipient,
                wrap.WrappedKey.Length))
            .ToArray();
        return new CryptoInfo(
            bootstrap.FormatVersion,
            bootstrap.AeadSuite,
            bootstrap.KdfSuite,
            bootstrap.KeyId,
            wraps,
            IsLegacyEnvelope: false,
            policy.AutoUpgradeOnOpen,
            [.. policy.AllowedReadSuites.OrderBy(static id => id)],
            [.. policy.RevokedSuites.OrderBy(static id => id)]);
    }

    /// <summary>Creates the info of a legacy v2 envelope database.</summary>
    /// <param name="keyId">The header encryption key id.</param>
    /// <param name="isPasswordMode">True for a password-derived wrapped DEK, false for raw-key mode.</param>
    /// <param name="policy">The active policy.</param>
    /// <returns>The crypto info.</returns>
    public static CryptoInfo Legacy(ushort keyId, bool isPasswordMode, CryptoPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return new CryptoInfo(
            FormatVersion: 2,
            ActiveAead: AeadSuiteId.Aes256GcmV1,
            KdfSuite: isPasswordMode ? KdfSuiteId.Pbkdf2Sha256V1 : null,
            keyId,
            isPasswordMode
                ? [new CryptoWrapInfo(KeyWrapSuiteId.Aes256GcmWrapV1, KdfSuiteId.Pbkdf2Sha256V1, 0, null, 60)]
                : [],
            IsLegacyEnvelope: true,
            policy.AutoUpgradeOnOpen,
            [.. policy.AllowedReadSuites.OrderBy(static id => id)],
            [.. policy.RevokedSuites.OrderBy(static id => id)]);
    }
}
