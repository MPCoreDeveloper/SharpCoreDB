// <copyright file="CryptoMigrationRunner.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

/// <summary>
/// Shared helpers of the crash-safe suite migration (issue #767, phase P3): the directory bootstrap writer,
/// option cloning and cleanup helpers.
/// </summary>
internal static partial class CryptoMigrationRunner
{
    /// <summary>Writes a <c>.crypto</c> bootstrap beside a directory database with a password wrap of a fresh DEK.</summary>
    /// <param name="directory">The database directory.</param>
    /// <param name="password">The master password.</param>
    /// <param name="policy">The crypto policy (write suite and KDF).</param>
    internal static void WriteDirectoryBootstrap(string directory, string password, CryptoPolicy policy)
    {
        var fullDirectory = System.IO.Path.GetFullPath(directory);
        var cryptoPath = System.IO.Path.Combine(fullDirectory, ".crypto");
        System.IO.File.WriteAllBytes(cryptoPath, BuildDirectoryBootstrap(password, policy, directory));
    }

    /// <summary>
    /// Creates the <c>.crypto</c> bootstrap of a new directory database if it does not exist yet. The create is
    /// attempted with <see cref="FileMode.CreateNew"/> so no separate existence probe is needed.
    /// </summary>
    /// <param name="directory">The database directory.</param>
    /// <param name="password">The master password.</param>
    /// <param name="policy">The crypto policy (write suite and KDF).</param>
    internal static void EnsureDirectoryBootstrap(string directory, string password, CryptoPolicy policy)
    {
        var fullDirectory = System.IO.Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(fullDirectory);
        var cryptoPath = System.IO.Path.Combine(fullDirectory, ".crypto");
        var bytes = BuildDirectoryBootstrap(password, policy, directory);
        try
        {
            using var stream = new System.IO.FileStream(
                cryptoPath,
                System.IO.FileMode.CreateNew,
                System.IO.FileAccess.Write,
                System.IO.FileShare.None);
            stream.Write(bytes);
        }
        catch (System.IO.IOException)
        {
            // The directory already has a crypto bootstrap; keep it.
        }
    }

    private static byte[] BuildDirectoryBootstrap(string password, CryptoPolicy policy, string directory)
    {
        policy.ValidateWrite(policy.WriteSuite, directory);
        var dek = RandomNumberGenerator.GetBytes(Constants.CryptoConstants.AES_KEY_SIZE);
        var core = new CryptoBootstrap
        {
            FormatVersion = 3,
            FileId = RandomNumberGenerator.GetBytes(CryptoBootstrap.FileIdSize),
            AeadSuite = policy.WriteSuite,
            KdfSuite = policy.WriteKdfSuite,
            KeyId = 1,
            KeyMaterialKind = CryptoBootstrap.KeyMaterialWrapped,
        };
        var wrap = CryptoEnvelope.CreatePasswordWrap(
            core, password, policy.WriteKdfSuite, Constants.CryptoConstants.PBKDF2_ITERATIONS, dek, "password");
        return (core with { Wraps = [wrap] }).Serialize();
    }
}
