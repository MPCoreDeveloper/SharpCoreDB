// <copyright file="CryptoMigrationRunner.SingleFile.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

/// <content>Crash-safe single-file suite migration.</content>
internal static partial class CryptoMigrationRunner
{
    internal static async Task<CryptoMigrationResult> MigrateSingleFileAsync(
        IDatabase source,
        string dbPath,
        string masterPassword,
        DatabaseOptions sourceOptions,
        AeadSuiteId targetSuite,
        CryptoMigrationOptions options,
        Func<string, string, DatabaseOptions, IDatabase> openTarget,
        CancellationToken cancellationToken)
    {
        var currentPolicy = sourceOptions.CryptoPolicy ?? CryptoPolicy.Default;
        var targetPolicy = currentPolicy.WithWrite(targetSuite).WithFormatV3();
        try
        {
            targetPolicy.ValidateWrite(targetSuite, dbPath);
        }
        catch (CryptoAgilityException ex)
        {
            return CryptoMigrationResult.Fail(targetSuite, ex.Message);
        }

        var fullPath = System.IO.Path.GetFullPath(dbPath);
        var tempPath = fullPath + ".migrate.tmp.scdb";
        var backupPath = fullPath + ".backup";
        try
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            TryDeleteFile(tempPath);
            source.Flush();
            options.OnCheckpoint?.Invoke("before-copy");
            var targetOptions = CloneSingleFileOptions(sourceOptions, targetPolicy);
            await CopyLogicalAsync(source, tempPath, masterPassword, targetOptions, openTarget, cancellationToken)
                .ConfigureAwait(false);
            options.OnCheckpoint?.Invoke("after-copy");

            if (!VerifyTarget(tempPath, masterPassword, sourceOptions, targetSuite, openTarget))
            {
                TryDeleteFile(tempPath);
                return CryptoMigrationResult.Fail(targetSuite, "The migrated file did not report the target suite.");
            }

            options.OnCheckpoint?.Invoke("after-verify");
            var keptBackup = SwapFile(tempPath, fullPath, backupPath, options);
            options.OnCheckpoint?.Invoke("after-swap");
            return CryptoMigrationResult.Ok(targetSuite, keptBackup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or InvalidOperationException or CryptoAgilityException)
        {
            TryDeleteFile(tempPath);
            return CryptoMigrationResult.Fail(targetSuite, ex.Message);
        }
    }

    private static bool VerifyTarget(
        string tempPath,
        string masterPassword,
        DatabaseOptions sourceOptions,
        AeadSuiteId targetSuite,
        Func<string, string, DatabaseOptions, IDatabase> openTarget)
    {
        var verifyOptions = CloneSingleFileOptions(sourceOptions, CryptoPolicy.For(targetSuite).WithFormatV3());
        var verify = openTarget(tempPath, masterPassword, verifyOptions);
        try
        {
            return verify.GetCryptoInfo().ActiveAead == targetSuite;
        }
        finally
        {
            (verify as IDisposable)?.Dispose();
        }
    }

    private static async Task CopyLogicalAsync(
        IDatabase source,
        string targetPath,
        string masterPassword,
        DatabaseOptions targetOptions,
        Func<string, string, DatabaseOptions, IDatabase> openTarget,
        CancellationToken cancellationToken)
    {
        IDatabase? target = null;
        try
        {
            target = openTarget(targetPath, masterPassword, targetOptions);
            LogicalDatabaseCopy.Copy(source, target);
            target.Flush();
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }

    private static string? SwapFile(string tempPath, string fullPath, string backupPath, CryptoMigrationOptions options)
    {
        options.OnCheckpoint?.Invoke("before-swap");
        if (!options.Backup)
        {
            System.IO.File.Move(tempPath, fullPath, overwrite: true);
            return null;
        }

        if (System.IO.File.Exists(backupPath))
        {
            System.IO.File.Delete(backupPath);
        }

        try
        {
            System.IO.File.Replace(tempPath, fullPath, backupPath, ignoreMetadataErrors: true);
        }
        catch (PlatformNotSupportedException)
        {
            System.IO.File.Move(fullPath, backupPath, overwrite: true);
            System.IO.File.Move(tempPath, fullPath, overwrite: true);
        }

        return backupPath;
    }
}
