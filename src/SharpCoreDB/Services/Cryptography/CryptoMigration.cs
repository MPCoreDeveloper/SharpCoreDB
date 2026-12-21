// <copyright file="CryptoMigration.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>Options for <c>UpgradeCryptoSuiteAsync</c> (issue #767, phase P3).</summary>
public sealed record CryptoMigrationOptions
{
    /// <summary>Gets a value indicating whether the original database is kept as a <c>.backup</c> copy.</summary>
    public bool Backup { get; init; } = true;

    /// <summary>Gets a value indicating whether the migrated target is reopened under the target policy before the swap.</summary>
    public bool Verify { get; init; } = true;

    /// <summary>Gets an optional checkpoint callback (named stages, for crash-injection tests and progress).</summary>
    public Action<string>? OnCheckpoint { get; init; }
}

/// <summary>The result of a crypto suite migration (issue #767, phase P3).</summary>
/// <param name="Success">True when the database is now protected by <paramref name="TargetSuite"/>.</param>
/// <param name="TargetSuite">The target AEAD suite, or null on failure.</param>
/// <param name="BackupPath">The path of the preserved backup, when one was kept.</param>
/// <param name="Error">The failure reason, or null on success.</param>
public sealed record CryptoMigrationResult(
    bool Success,
    AeadSuiteId? TargetSuite,
    string? BackupPath,
    string? Error)
{
    /// <summary>Creates a successful migration result.</summary>
    /// <param name="suite">The target suite.</param>
    /// <param name="backupPath">The backup path, when kept.</param>
    /// <returns>The result.</returns>
    public static CryptoMigrationResult Ok(AeadSuiteId suite, string? backupPath) =>
        new(true, suite, backupPath, null);

    /// <summary>Creates a failed migration result.</summary>
    /// <param name="suite">The target suite, when known.</param>
    /// <param name="error">The failure reason.</param>
    /// <returns>The result.</returns>
    public static CryptoMigrationResult Fail(AeadSuiteId? suite, string error) =>
        new(false, suite, null, error);
}
