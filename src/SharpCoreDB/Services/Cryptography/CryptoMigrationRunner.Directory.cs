// <copyright file="CryptoMigrationRunner.Directory.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <content>Crash-safe directory-layout suite migration.</content>
internal sealed record DirectoryMigrationRequest(
    IDatabase Source,
    string DbPath,
    string MasterPassword,
    CryptoPolicy CurrentPolicy,
    AeadSuiteId TargetSuite,
    CryptoMigrationOptions Options,
    Func<string, string, CryptoPolicy, IDatabase> OpenTarget,
    Action? BeforeSwap);

internal static partial class CryptoMigrationRunner
{
    internal static async Task<CryptoMigrationResult> MigrateDirectoryAsync(
        DirectoryMigrationRequest request, CancellationToken cancellationToken)
    {
        var source = request.Source;
        var dbPath = request.DbPath;
        var masterPassword = request.MasterPassword;
        var currentPolicy = request.CurrentPolicy;
        var targetSuite = request.TargetSuite;
        var options = request.Options;
        var openTarget = request.OpenTarget;
        var beforeSwap = request.BeforeSwap;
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
        var tempPath = fullPath + ".migrate.tmp";
        var backupPath = fullPath + ".backup";
        try
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            TryDeleteDirectory(tempPath);
            source.Flush();
            options.OnCheckpoint?.Invoke("before-copy");
            System.IO.Directory.CreateDirectory(tempPath);
            WriteDirectoryBootstrap(tempPath, masterPassword, targetPolicy);

            IDatabase? target = null;
            try
            {
                target = openTarget(tempPath, masterPassword, targetPolicy);
                LogicalDatabaseCopy.Copy(source, target);
                target.Flush();
            }
            finally
            {
                (target as IDisposable)?.Dispose();
            }

            options.OnCheckpoint?.Invoke("after-copy");
            if (options.Verify && !await VerifyDirectoryTargetAsync(
                    tempPath, masterPassword, targetSuite, openTarget).ConfigureAwait(false))
            {
                TryDeleteDirectory(tempPath);
                return CryptoMigrationResult.Fail(targetSuite, "The migrated directory did not verify under the target suite.");
            }

            options.OnCheckpoint?.Invoke("after-verify");
            options.OnCheckpoint?.Invoke("before-swap");
            beforeSwap?.Invoke();
            var keptBackup = SwapDirectory(tempPath, fullPath, backupPath, options);
            options.OnCheckpoint?.Invoke("after-swap");
            return CryptoMigrationResult.Ok(targetSuite, keptBackup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
            or InvalidOperationException or CryptoAgilityException)
        {
            TryDeleteDirectory(tempPath);
            return CryptoMigrationResult.Fail(targetSuite, ex.Message);
        }
    }

    private static async Task<bool> VerifyDirectoryTargetAsync(
        string tempPath,
        string masterPassword,
        AeadSuiteId targetSuite,
        Func<string, string, CryptoPolicy, IDatabase> openTarget)
    {
        await Task.Yield();
        IDatabase? verify = null;
        try
        {
            verify = openTarget(tempPath, masterPassword, CryptoPolicy.For(targetSuite).WithFormatV3());
            return verify.GetCryptoInfo().ActiveAead == targetSuite;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or InvalidOperationException or CryptoAgilityException)
        {
            return false;
        }
        finally
        {
            (verify as IDisposable)?.Dispose();
        }
    }

    private static string? SwapDirectory(
        string tempPath, string fullPath, string backupPath, CryptoMigrationOptions options)
    {
        options.OnCheckpoint?.Invoke("before-swap");
        if (!options.Backup)
        {
            if (System.IO.Directory.Exists(fullPath))
            {
                System.IO.Directory.Delete(fullPath, recursive: true);
            }

            System.IO.Directory.Move(tempPath, fullPath);
            return null;
        }

        TryDeleteDirectory(backupPath);
        DatabaseFactory.MoveWithRetry(
            System.IO.Directory.Move, fullPath, backupPath, DatabaseFactory.DirectorySwapAttempts, System.Threading.Thread.Sleep);
        try
        {
            DatabaseFactory.MoveWithRetry(
                System.IO.Directory.Move, tempPath, fullPath, DatabaseFactory.DirectorySwapAttempts, System.Threading.Thread.Sleep);
        }
        catch
        {
            System.IO.Directory.Move(backupPath, fullPath);
            throw;
        }

        return backupPath;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path))
            {
                System.IO.Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
