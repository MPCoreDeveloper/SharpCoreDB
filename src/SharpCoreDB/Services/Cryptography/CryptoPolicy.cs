// <copyright file="CryptoPolicy.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>
/// The crypto policy (issue #767): which suites may be read, which suite new data is written with, which
/// suites are revoked and whether an admin migration may open a revoked file. A file can never select a
/// suite outside the policy: unknown, revoked and disallowed suites fail closed.
/// </summary>
public sealed partial record CryptoPolicy
{
    private static readonly IReadOnlySet<AeadSuiteId> BuiltInAeadSuites =
        new HashSet<AeadSuiteId> { AeadSuiteId.Aes256GcmV1, AeadSuiteId.ChaCha20Poly1305V1 };

    /// <summary>Gets the default policy: write the legacy AES-256-GCM suite, read all built-in suites, nothing revoked.</summary>
    public static CryptoPolicy Default { get; } = new();

    /// <summary>Gets the AEAD suites this policy allows for reading.</summary>
    public IReadOnlySet<AeadSuiteId> AllowedReadSuites { get; init; } = BuiltInAeadSuites;

    /// <summary>Gets the AEAD suite new (or migrated) data is written with.</summary>
    public AeadSuiteId WriteSuite { get; init; } = AeadSuiteId.Aes256GcmV1;

    /// <summary>Gets the KDF suite used for new password wraps.</summary>
    public KdfSuiteId WriteKdfSuite { get; init; } = KdfSuiteId.Pbkdf2Sha256V1;

    /// <summary>Gets the AEAD suites that are revoked (considered broken) and fail closed.</summary>
    public IReadOnlySet<AeadSuiteId> RevokedSuites { get; init; } = new HashSet<AeadSuiteId>();

    /// <summary>Gets a value indicating whether an admin policy may open revoked files solely to migrate them.</summary>
    public bool AllowRevokedForMigration { get; init; }

    /// <summary>Gets a value indicating whether new wraps must use a hybrid key-wrap suite.</summary>
    public bool RequireHybridWrap { get; init; }

    /// <summary>Gets the minimum symmetric key size in bits that policy accepts.</summary>
    public int MinKeyBits { get; init; } = 256;

    /// <summary>Gets a value indicating whether read-write opens may migrate to <see cref="WriteSuite"/> automatically.</summary>
    public bool AutoUpgradeOnOpen { get; init; }

    /// <summary>Gets a value indicating whether new encrypted files use the agile v3 format (CryptoBootstrap).</summary>
    public bool UseFormatV3 { get; init; }

    /// <summary>Creates a policy that reads and writes only <paramref name="suite"/>.</summary>
    /// <param name="suite">The AEAD suite.</param>
    public static CryptoPolicy For(AeadSuiteId suite) => new()
    {
        AllowedReadSuites = new HashSet<AeadSuiteId> { suite },
        WriteSuite = suite,
    };

    /// <summary>Creates a policy that allows reading the given suites (write stays the legacy default).</summary>
    /// <param name="suites">The AEAD suites that may be read.</param>
    public static CryptoPolicy ForRead(params AeadSuiteId[] suites) => new()
    {
        AllowedReadSuites = new HashSet<AeadSuiteId>(suites),
    };

    /// <summary>Returns a copy of this policy that writes with <paramref name="suite"/>.</summary>
    /// <param name="suite">The write suite.</param>
    public CryptoPolicy WithWrite(AeadSuiteId suite) => this with { WriteSuite = suite };

    /// <summary>Returns a copy of this policy with the given suites added to the allowed read set.</summary>
    /// <param name="suites">The additional readable suites.</param>
    public CryptoPolicy WithAllowedRead(params AeadSuiteId[] suites)
    {
        var allowed = new HashSet<AeadSuiteId>(AllowedReadSuites);
        allowed.UnionWith(suites);
        return this with { AllowedReadSuites = allowed };
    }

    /// <summary>Returns a copy of this policy that revokes the given suites.</summary>
    /// <param name="suites">The suites to revoke.</param>
    public CryptoPolicy WithRevoked(params AeadSuiteId[] suites)
    {
        var revoked = new HashSet<AeadSuiteId>(RevokedSuites);
        revoked.UnionWith(suites);
        return this with { RevokedSuites = revoked };
    }

    /// <summary>Returns a copy of this policy where an admin migration may open a revoked file.</summary>
    public CryptoPolicy WithRevokedForMigration() => this with { AllowRevokedForMigration = true };

    /// <summary>Returns a copy of this policy with automatic upgrade on open enabled or disabled.</summary>
    /// <param name="enabled">Whether read-write opens may auto-upgrade.</param>
    public CryptoPolicy WithAutoUpgrade(bool enabled = true) => this with { AutoUpgradeOnOpen = enabled };

    /// <summary>Returns a copy of this policy that creates new encrypted files in the agile v3 format.</summary>
    /// <param name="enabled">Whether new encrypted files use the agile v3 format.</param>
    public CryptoPolicy WithFormatV3(bool enabled = true) => this with { UseFormatV3 = enabled };
}
