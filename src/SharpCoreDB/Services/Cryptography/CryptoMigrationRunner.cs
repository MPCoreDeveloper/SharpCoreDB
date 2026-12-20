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
        var bytes = (core with { Wraps = [wrap] }).Serialize();
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(directory, ".crypto"), bytes);
    }

    internal static DatabaseOptions CloneSingleFileOptions(DatabaseOptions source, CryptoPolicy policy)
    {
        var rawKey = source.EncryptionKey;
        return new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = true,
            CreateImmediately = true,
            EncryptionPassword = source.EncryptionPassword,
            EncryptionKey = rawKey is null ? null : [.. rawKey],
            EncryptionKeyDerivationIterations = source.EncryptionKeyDerivationIterations,
            PageSize = source.PageSize,
            BlockCompression = source.BlockCompression,
            CompressionThreshold = source.CompressionThreshold,
            EnableMemoryMapping = source.EnableMemoryMapping,
            WalBufferSizePages = source.WalBufferSizePages,
            DatabaseConfig = source.DatabaseConfig,
            CryptoPolicy = policy,
        };
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }
        catch (IOException)
        {
            // best effort: a leftover temp file is not worth hiding the failure
        }
    }
}
