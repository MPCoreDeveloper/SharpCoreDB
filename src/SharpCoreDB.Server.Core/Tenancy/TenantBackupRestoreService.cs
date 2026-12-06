// <copyright file="TenantBackupRestoreService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core.Security;

namespace SharpCoreDB.Server.Core.Tenancy;

/// <summary>
/// Handles tenant-scoped backup export and restore operations with validation and rollback.
/// </summary>
public sealed class TenantBackupRestoreService(
    DatabaseRegistry databaseRegistry,
    TenantCatalogRepository catalogRepository,
    ITenantEncryptionKeyProvider tenantEncryptionKeyProvider,
    ILogger<TenantBackupRestoreService> logger)
{
    /// <summary>
    /// Creates a backup export for a tenant database.
    /// </summary>
    public async Task<TenantBackupOperation> CreateBackupAsync(
        string tenantId,
        string databaseName,
        string backupDirectory,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        // Path-traversal guard: tenant/database identifiers are used to build
        // file system paths and must never contain separators or parent references.
        EnsureSafePathSegment(tenantId, nameof(tenantId));
        EnsureSafePathSegment(databaseName, nameof(databaseName));
        backupDirectory = EnsureAbsolutePath(backupDirectory, nameof(backupDirectory));

        var mapping = await catalogRepository.GetTenantDatabaseAsync(tenantId, databaseName, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Tenant database mapping not found for tenant '{tenantId}' and database '{databaseName}'.");

        var operation = new TenantBackupOperation
        {
            OperationId = Guid.NewGuid().ToString("N"),
            TenantId = tenantId,
            DatabaseName = databaseName,
            BackupPath = BuildBackupPath(backupDirectory, tenantId, databaseName),
            StartedAt = DateTime.UtcNow,
            Status = TenantDataOperationStatus.InProgress,
        };

        await catalogRepository.RecordLifecycleEventAsync(
            tenantId,
            "TenantBackupStarted",
            TenantEventStatus.InProgress,
            $"Backup started for database '{databaseName}'.",
            cancellationToken).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(backupDirectory);
            await CopyPathAsync(mapping.DatabasePath, operation.BackupPath, cancellationToken).ConfigureAwait(false);

            operation.BackupSizeBytes = GetPathSizeBytes(operation.BackupPath);
            operation.Status = TenantDataOperationStatus.Completed;
            operation.CompletedAt = DateTime.UtcNow;

            await catalogRepository.RecordLifecycleEventAsync(
                tenantId,
                "TenantBackupCompleted",
                TenantEventStatus.Completed,
                $"Backup created at '{operation.BackupPath}'.",
                cancellationToken).ConfigureAwait(false);

            return operation;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to back up tenant '{TenantId}' database '{DatabaseName}'",
                tenantId,
                databaseName);

            operation.Status = TenantDataOperationStatus.Failed;
            operation.CompletedAt = DateTime.UtcNow;
            operation.ErrorMessage = ex.Message;

            await catalogRepository.RecordLifecycleEventAsync(
                tenantId,
                "TenantBackupFailed",
                TenantEventStatus.Failed,
                ex.Message,
                cancellationToken).ConfigureAwait(false);

            return operation;
        }
    }

    /// <summary>
    /// Restores a tenant database from a backup export with validation and rollback.
    /// </summary>
    public async Task<TenantRestoreOperation> RestoreBackupAsync(
        string tenantId,
        string databaseName,
        string backupPath,
        string? targetDatabasePath,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        // Path-traversal guard: tenant/database identifiers are used to build
        // file system paths and must never contain separators or parent references.
        EnsureSafePathSegment(tenantId, nameof(tenantId));
        EnsureSafePathSegment(databaseName, nameof(databaseName));
        backupPath = EnsureAbsolutePath(backupPath, nameof(backupPath));
        if (targetDatabasePath is not null)
        {
            targetDatabasePath = EnsureAbsolutePath(targetDatabasePath, nameof(targetDatabasePath));
        }

        if (!PathExists(backupPath))
        {
            throw new FileNotFoundException("Backup artifact not found.", backupPath);
        }

        var mapping = await catalogRepository.GetTenantDatabaseAsync(tenantId, databaseName, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Tenant database mapping not found for tenant '{tenantId}' and database '{databaseName}'.");

        var restorePath = string.IsNullOrWhiteSpace(targetDatabasePath)
            ? mapping.DatabasePath
            : targetDatabasePath;

        var operation = new TenantRestoreOperation
        {
            OperationId = Guid.NewGuid().ToString("N"),
            TenantId = tenantId,
            DatabaseName = databaseName,
            SourceBackupPath = backupPath,
            RestoredDatabasePath = restorePath,
            StartedAt = DateTime.UtcNow,
            Status = TenantDataOperationStatus.InProgress,
        };

        await catalogRepository.RecordLifecycleEventAsync(
            tenantId,
            "TenantRestoreStarted",
            TenantEventStatus.InProgress,
            $"Restore started for database '{databaseName}' from '{backupPath}'.",
            cancellationToken).ConfigureAwait(false);

        var rollbackCopyPath = PathExists(restorePath)
            ? $"{restorePath}.rollback-{Guid.NewGuid():N}"
            : null;
        var wasRegistered = databaseRegistry.DatabaseExists(databaseName);

        try
        {
            if (rollbackCopyPath is not null)
            {
                await CopyPathAsync(restorePath, rollbackCopyPath, cancellationToken).ConfigureAwait(false);
            }

            if (wasRegistered)
            {
                await databaseRegistry.UnregisterDatabaseRuntimeAsync(databaseName, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            await ReplacePathAsync(backupPath, restorePath, cancellationToken).ConfigureAwait(false);

            await ValidateDatabaseFileAsync(mapping, restorePath, cancellationToken).ConfigureAwait(false);
            operation.ValidationPassed = true;

            if (!string.Equals(mapping.DatabasePath, restorePath, StringComparison.Ordinal))
            {
                await catalogRepository.UpdateTenantDatabaseLocationAsync(
                    tenantId,
                    databaseName,
                    restorePath,
                    mapping.StorageMode,
                    cancellationToken).ConfigureAwait(false);
            }

            if (wasRegistered)
            {
                await RegisterMappingAsync(mapping with { DatabasePath = restorePath }, cancellationToken).ConfigureAwait(false);
            }

            operation.Status = TenantDataOperationStatus.Completed;
            operation.CompletedAt = DateTime.UtcNow;

            await catalogRepository.RecordLifecycleEventAsync(
                tenantId,
                "TenantRestoreCompleted",
                TenantEventStatus.Completed,
                $"Restore completed for database '{databaseName}'.",
                cancellationToken).ConfigureAwait(false);

            return operation;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to restore tenant '{TenantId}' database '{DatabaseName}'",
                tenantId,
                databaseName);

            operation.Status = TenantDataOperationStatus.Failed;
            operation.CompletedAt = DateTime.UtcNow;
            operation.ErrorMessage = ex.Message;

            if (rollbackCopyPath is not null && PathExists(rollbackCopyPath))
            {
                await ReplacePathAsync(rollbackCopyPath, restorePath, cancellationToken).ConfigureAwait(false);
                operation.RollbackApplied = true;
            }

            if (wasRegistered)
            {
                try
                {
                    await RegisterMappingAsync(mapping, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception registerEx)
                {
                    logger.LogError(registerEx,
                        "Failed to re-register original database '{DatabaseName}' after restore rollback",
                        databaseName);
                }
            }

            await catalogRepository.RecordLifecycleEventAsync(
                tenantId,
                "TenantRestoreFailed",
                TenantEventStatus.Failed,
                ex.Message,
                cancellationToken).ConfigureAwait(false);

            return operation;
        }
        finally
        {
            if (rollbackCopyPath is not null && PathExists(rollbackCopyPath))
            {
                try
                {
                    DeletePath(rollbackCopyPath);
                }
                catch (IOException ioEx)
                {
                    logger.LogWarning(ioEx, "Failed to delete temporary rollback copy '{RollbackCopyPath}'", rollbackCopyPath);
                }
            }
        }
    }

    private async Task RegisterMappingAsync(TenantDatabaseMapping mapping, CancellationToken cancellationToken)
    {
        var encryptionMaterial = mapping.EncryptionEnabled
            ? await tenantEncryptionKeyProvider.ResolveDatabaseKeyAsync(
                mapping.TenantId,
                mapping.DatabaseName,
                mapping.EncryptionKeyReference,
                cancellationToken).ConfigureAwait(false)
            : TenantDatabaseEncryptionMaterial.Disabled();

        await databaseRegistry.RegisterDatabaseRuntimeAsync(
            mapping.DatabaseName,
            mapping.DatabasePath,
            storageMode: mapping.StorageMode,
            connectionPoolSize: 50,
            encryptionEnabled: encryptionMaterial.EncryptionEnabled,
            encryptionMasterPassword: encryptionMaterial.KeyMaterial,
            encryptionKeyReference: encryptionMaterial.KeyReference,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task ValidateDatabaseFileAsync(
        TenantDatabaseMapping mapping,
        string databasePath,
        CancellationToken cancellationToken)
    {
        var validationConfig = new DatabaseInstanceConfiguration
        {
            Name = $"validate-{mapping.DatabaseName}-{Guid.NewGuid():N}",
            DatabasePath = databasePath,
            StorageMode = mapping.StorageMode,
            ConnectionPoolSize = 1,
            EncryptionEnabled = mapping.EncryptionEnabled,
            EncryptionKeyFile = mapping.EncryptionKeyReference,
            EncryptionMasterPassword = mapping.EncryptionEnabled
                ? (await tenantEncryptionKeyProvider.ResolveDatabaseKeyAsync(
                    mapping.TenantId,
                    mapping.DatabaseName,
                    mapping.EncryptionKeyReference,
                    cancellationToken).ConfigureAwait(false)).KeyMaterial
                : null,
            IsReadOnly = true,
        };

        await using var validationInstance = new DatabaseInstance(validationConfig, logger);
        await validationInstance.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildBackupPath(string backupDirectory, string tenantId, string databaseName)
    {
        // tenantId/databaseName were validated by EnsureSafePathSegment (single path segment, no
        // separators or '..'); Path.GetFileName is applied again as belt-and-braces so no traversal
        // can survive into the backup file name.
        var fileName = $"tenant-{Path.GetFileName(tenantId)}-{Path.GetFileName(databaseName)}-{DateTime.UtcNow:yyyyMMddHHmmss}.backup";
        var fullPath = Path.GetFullPath(Path.Combine(backupDirectory, fileName));

        // Defense in depth: the resolved path must stay inside the configured backup directory.
        if (!IsPathWithinRoot(backupDirectory, fullPath))
        {
            throw new ArgumentException(
                "The backup path escapes the configured backup directory.",
                nameof(backupDirectory));
        }

        return fullPath;
    }

    /// <summary>
    /// Ensures a value used as a single path segment (tenant/database identifier)
    /// contains no path separators, null characters, or parent references.
    /// </summary>
    private static void EnsureSafePathSegment(string value, string paramName)
    {
        if (value.IndexOfAny(['/', '\\', '\0']) >= 0 || value.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"'{paramName}' must not contain path separators, null characters, or '..'.",
                paramName);
        }
    }

    /// <summary>
    /// Normalizes a path supplied by a caller to an absolute, well-formed path.
    /// </summary>
    private static string EnsureAbsolutePath(string path, string paramName)
    {
        if (path.IndexOf('\0') >= 0)
        {
            throw new ArgumentException($"'{paramName}' must not contain null characters.", paramName);
        }

        return Path.GetFullPath(path);
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> resolves inside <paramref name="rootPath"/>.
    /// </summary>
    private static bool IsPathWithinRoot(string rootPath, string candidatePath)
    {
        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ReplacePathAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
    {
        if (PathExists(targetPath))
        {
            DeletePath(targetPath);
        }

        await CopyPathAsync(sourcePath, targetPath, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task CopyPathAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        // Normalize to absolute, well-formed paths before any filesystem operation.
        sourcePath = Path.GetFullPath(sourcePath);
        targetPath = Path.GetFullPath(targetPath);

        if (Directory.Exists(sourcePath))
        {
            Directory.CreateDirectory(targetPath);

            foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(sourcePath, directory);
                Directory.CreateDirectory(Path.Combine(targetPath, relative));
            }

            foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(sourcePath, file);
                var destinationFile = Path.Combine(targetPath, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationFile) ?? targetPath);
                await CopyFileAsync(file, destinationFile, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (File.Exists(sourcePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? Directory.GetCurrentDirectory());
            await CopyFileAsync(sourcePath, targetPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new FileNotFoundException("Source path not found.", sourcePath);
    }

    private static long GetPathSizeBytes(string path)
    {
        path = Path.GetFullPath(path);

        if (File.Exists(path))
        {
            return new FileInfo(path).Length;
        }

        if (Directory.Exists(path))
        {
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(static file => new FileInfo(file).Length);
        }

        return 0;
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void DeletePath(string path)
    {
        path = Path.GetFullPath(path);

        if (File.Exists(path))
        {
            File.Delete(path);
            return;
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static async Task CopyFileAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        // Normalize to absolute, well-formed paths before any filesystem operation.
        sourcePath = Path.GetFullPath(sourcePath);
        targetPath = Path.GetFullPath(targetPath);

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        await using var target = new FileStream(
            targetPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
        await target.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a database without probing the filesystem: the caller knows the layout. Probing with
    /// <c>File.Exists</c> / <c>Directory.Exists</c> is the "filesystem oracle" pattern (Sonar S6549) and a TOCTOU
    /// window besides, so the layout is a parameter instead of a probe.
    /// </summary>
    /// <param name="sourcePath">The database path to copy.</param>
    /// <param name="targetPath">The destination.</param>
    /// <param name="isSingleFile">Whether the database is a single file (<c>.scdb</c>) rather than a directory.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the copy is done.</returns>
    internal static async Task CopyDatabaseAsync(
        string sourcePath,
        string targetPath,
        bool isSingleFile,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        // Normalize to absolute, well-formed paths before any filesystem operation.
        sourcePath = Path.GetFullPath(sourcePath);
        targetPath = Path.GetFullPath(targetPath);

        if (isSingleFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? Directory.GetCurrentDirectory());
            await CopyFileAsync(sourcePath, targetPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(targetPath);

        foreach (var directory in Directory.EnumerateDirectories(sourcePath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(targetPath, Path.GetRelativePath(sourcePath, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destinationFile = Path.Combine(targetPath, Path.GetRelativePath(sourcePath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile) ?? targetPath);
            await CopyFileAsync(file, destinationFile, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Total size of a copied database, chosen by layout rather than by probing (same reason as
    /// <see cref="CopyDatabaseAsync"/>), used by the backup manifest.
    /// </summary>
    /// <param name="path">The copied path.</param>
    /// <param name="isSingleFile">Whether the copy is one file rather than a directory tree.</param>
    /// <returns>The size in bytes.</returns>
    internal static long SizeOfPath(string path, bool isSingleFile)
    {
        if (isSingleFile)
        {
            return new FileInfo(path).Length;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

}
