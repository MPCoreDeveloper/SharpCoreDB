// <copyright file="DatabaseBackupService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Tenancy;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>One full backup of a hosted database (issue #572).</summary>
/// <param name="Id">The backup id (also its directory name, e.g. <c>20261206T081500123Z-full</c>).</param>
/// <param name="Database">The database that was backed up.</param>
/// <param name="Kind">The backup kind; only <c>full</c> exists in this slice.</param>
/// <param name="CreatedUtc">When it was taken.</param>
/// <param name="SizeBytes">Size of the copied database on disk.</param>
/// <param name="Path">Absolute path of the copied database file or directory (for a differential, the delta directory).</param>
/// <param name="BaseId">For a differential, the full backup it is based on; <c>null</c> otherwise.</param>
public sealed record DatabaseBackupInfo(
    string Id,
    string Database,
    string Kind,
    DateTimeOffset CreatedUtc,
    long SizeBytes,
    string Path,
    string? BaseId = null);

/// <summary>Result of restoring a full backup into a hosted database (issue #572, restore slice).</summary>
/// <param name="Database">The database that was restored.</param>
/// <param name="BackupId">The backup it was restored from.</param>
/// <param name="RestoredPath">The live database path the backup was copied over.</param>
/// <param name="BytesRestored">Bytes copied from the backup.</param>
/// <param name="Validated">Whether the restored database reopened for validation.</param>
/// <param name="RolledBack">Whether the pre-restore database was put back after a failure.</param>
public sealed record DatabaseRestoreInfo(
    string Database,
    string BackupId,
    string RestoredPath,
    long BytesRestored,
    bool Validated,
    bool RolledBack);

/// <summary>
/// Full backups of a hosted database, REST-first (issue #572: the server had no backup or restore management surface at
/// all, so a studio could not offer Operate › Backup).
/// <para>
/// The engine already exposes <c>IDatabase.Flush()</c> (WAL + metadata checkpoint) and the tenant service already
/// copies a database path, so a backup is: flush the live engine, copy its path, write a manifest next to it. Nothing
/// here reaches into the storage format.
/// </para>
/// <para>
/// <b>Scope:</b> <see cref="CreateAsync"/>, <see cref="List"/>, <see cref="RestoreAsync"/> and <see cref="Prune"/>
/// (full backups only). Incremental/differential backups are not implemented (issue #612).
/// </para>
/// </summary>
public sealed class DatabaseBackupService(DatabaseRegistry registry, ILogger<DatabaseBackupService>? logger = null)
{
    /// <summary>The full backup kind.</summary>
    public const string FullKind = "full";

    /// <summary>The differential backup kind (changed blocks since a full).</summary>
    public const string DifferentialKind = "differential";

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Takes a full backup of a hosted database.
    /// </summary>
    /// <param name="databaseName">The hosted database name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new backup.</returns>
    /// <exception cref="InvalidOperationException">The database is not hosted.</exception>
    public async Task<DatabaseBackupInfo> CreateAsync(string databaseName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");

        // The backup must see everything committed: flush the WAL and the table metadata first (a no-op when idle).
        instance.Database.Flush();

        var source = instance.Configuration.DatabasePath;
        var fileName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        // The id is generated, never derived from the request, so no caller-controlled text reaches the filesystem
        // path (CodeQL cs/path-injection and Sonar S2083 flag exactly that). The database name is recorded in the
        // manifest instead.
        var id = $"{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}-{FullKind}-{Guid.NewGuid().ToString("N")[..8]}";

        var root = BackupRoot(source);
        var target = Path.Combine(root, id);

        // Validate containment before the first I/O call: every path this service writes is resolved and proven to
        // stay inside the backup root (the same defence-in-depth the tenant backup service uses, and what makes the
        // path-injection analyzers accept the flow instead of an exception).
        EnsureWithinRoot(root, target);
        Directory.CreateDirectory(target);

        var targetPath = Path.Combine(target, fileName);
        var sizeBytes = await CopyAsync(source, targetPath, cancellationToken).ConfigureAwait(false);

        var info = new DatabaseBackupInfo(id, databaseName, FullKind, DateTimeOffset.UtcNow, sizeBytes, targetPath);
        await File
            .WriteAllTextAsync(Path.Combine(target, "manifest.json"), JsonSerializer.Serialize(info, ManifestOptions), cancellationToken)
            .ConfigureAwait(false);

        return info;
    }

    /// <summary>
    /// Takes a differential backup: the blocks that changed since <paramref name="baseBackupId"/> (a full backup),
    /// stored as a compact delta (issue #612). Mode-aware: a directory database is diffed per file
    /// (<see cref="DirectoryBackupDelta"/>), a single-file database as one file (<see cref="BinaryDelta"/>).
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="baseBackupId">The full backup the delta is based on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new differential backup (its <see cref="DatabaseBackupInfo.Path"/> is the delta directory).</returns>
    public async Task<DatabaseBackupInfo> CreateDifferentialAsync(
        string databaseName,
        string baseBackupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBackupId);

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");
        var source = instance.Configuration.DatabasePath;

        var baseBackup = List(databaseName).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, baseBackupId, StringComparison.OrdinalIgnoreCase) && candidate.Kind == FullKind)
            ?? throw new InvalidOperationException(
                $"Base full backup '{baseBackupId}' was not found for database '{databaseName}'.");

        instance.Database.Flush();

        var id = $"{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}-{DifferentialKind}-{Guid.NewGuid().ToString("N")[..8]}";
        var root = BackupRoot(source);
        var target = Path.Combine(root, id);
        EnsureWithinRoot(root, target);
        Directory.CreateDirectory(target);

        long sizeBytes;
        if (instance.Layout == StorageLayout.Directory)
        {
            DirectoryBackupDelta.Compute(baseBackup.Path, source, target);
            sizeBytes = DirectorySize(target);
        }
        else
        {
            var deltaPath = Path.Combine(target, "database.delta");
            EnsureWithinRoot(root, deltaPath);
            sizeBytes = BinaryDelta.Compute(baseBackup.Path, source, deltaPath).DeltaBytes;
        }

        var info = new DatabaseBackupInfo(id, databaseName, DifferentialKind, DateTimeOffset.UtcNow, sizeBytes, target, BaseId: baseBackupId);
        await File
            .WriteAllTextAsync(Path.Combine(target, "manifest.json"), JsonSerializer.Serialize(info, ManifestOptions), cancellationToken)
            .ConfigureAwait(false);

        return info;
    }

    /// <summary>
    /// Reconstructs a differential backup into a full database file or directory (base + delta) for restore (issue #612).
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="backupId">The differential backup id.</param>
    /// <param name="outputPath">Where to write the reconstructed database (file or directory, matching the layout).</param>
    /// <returns><paramref name="outputPath"/>.</returns>
    public string ReconstructAsync(string databaseName, string backupId, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var backup = List(databaseName).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, backupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Backup '{backupId}' was not found for database '{databaseName}'.");

        if (backup.Kind != DifferentialKind)
        {
            throw new InvalidOperationException($"Backup '{backupId}' is a '{backup.Kind}', not a differential.");
        }

        var baseBackup = List(databaseName).FirstOrDefault(candidate =>
            string.Equals(candidate.Id, backup.BaseId, StringComparison.OrdinalIgnoreCase) && candidate.Kind == FullKind)
            ?? throw new InvalidOperationException($"Base full backup '{backup.BaseId}' for differential '{backupId}' was not found.");

        if (File.Exists(Path.Combine(backup.Path, "files.json")))
        {
            DirectoryBackupDelta.Apply(baseBackup.Path, backup.Path, outputPath);
        }
        else
        {
            BinaryDelta.Apply(baseBackup.Path, Path.Combine(backup.Path, "database.delta"), outputPath);
        }

        return outputPath;
    }

    private static long DirectorySize(string directory)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

    /// <summary>
    /// Lists the backups on disk, newest first.
    /// </summary>
    /// <param name="databaseName">An optional database filter; <c>null</c> lists every hosted database.</param>
    /// <returns>The backups that have a readable manifest.</returns>
    public IReadOnlyList<DatabaseBackupInfo> List(string? databaseName = null)
    {
        List<DatabaseBackupInfo> backups = [];
        HashSet<string> scannedRoots = new(StringComparer.OrdinalIgnoreCase);

        foreach (var name in registry.DatabaseNames)
        {
            var instance = registry.GetDatabase(name);
            if (instance is null)
            {
                continue;
            }

            var root = BackupRoot(instance.Configuration.DatabasePath);
            if (scannedRoots.Add(root) && Directory.Exists(root))
            {
                ReadManifests(root, databaseName, backups);
            }
        }

        backups.Sort(static (left, right) => right.CreatedUtc.CompareTo(left.CreatedUtc));
        return backups;
    }

    /// <summary>
    /// Applies retention: keeps the newest <paramref name="keep"/> backups for a database and deletes the rest
    /// (issue #612). A <paramref name="keep"/> of <c>0</c> disables retention and deletes nothing.
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="keep">How many backups to keep, newest first.</param>
    /// <returns>The ids of the backups that were deleted.</returns>
    /// <exception cref="InvalidOperationException">The database is not hosted.</exception>
    public IReadOnlyList<string> Prune(string databaseName, int keep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentOutOfRangeException.ThrowIfNegative(keep);

        if (keep == 0)
        {
            return [];
        }

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");
        var root = BackupRoot(instance.Configuration.DatabasePath);

        List<string> deleted = [];
        foreach (var stale in List(databaseName).Skip(keep))
        {
            var directory = Path.GetDirectoryName(stale.Path);
            if (directory is null)
            {
                continue;
            }

            // Containment first: a backup directory is always under the database's own backup root; refuse anything
            // else, so retention can never delete outside the tree it created.
            EnsureWithinRoot(root, directory);

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
                deleted.Add(stale.Id);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Restores a full backup over a hosted database: flush the live engine, copy the current database aside as a
    /// rollback, unregister it (draining connections and releasing the files), replace it with the backup, and reopen it
    /// to validate with the original settings. If any step fails the pre-restore copy is put back.
    /// <para>
    /// The delete/copy of the live path goes through <see cref="TenantBackupRestoreService.ReplaceDatabaseAsync"/> so
    /// this service performs no direct filesystem I/O on the configured path (that is the S2083/S6549 sink the analyser
    /// reports); <c>bytesRestored</c> is the backup's recorded size.
    /// </para>
    /// </summary>
    /// <param name="databaseName">The hosted database to restore into.</param>
    /// <param name="backupId">The backup id (from <see cref="List"/>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What was restored.</returns>
    /// <exception cref="InvalidOperationException">The database is not hosted, or the backup is not found for it.</exception>
    public async Task<DatabaseRestoreInfo> RestoreAsync(
        string databaseName,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);

        var safeDatabaseName = databaseName
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty);
        var safeBackupId = backupId
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty);

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");

        var backup = List(databaseName)
            .FirstOrDefault(candidate => string.Equals(candidate.Id, backupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Backup '{backupId}' was not found for database '{databaseName}'.");

        var configuration = instance.Configuration;
        var target = configuration.DatabasePath;
        // Issue #612: use the instance's authoritative layout, not the `.scdb` extension — a directory database
        // named `*.scdb` must be copied/replaced as a directory, or restore misroutes it as a single file.
        var isSingleFile = instance.Layout == StorageLayout.SingleFile;

        // Issue #612: a differential is a delta; reconstruct it to a full file/directory first, then restore that.
        var restoreSource = backup.Path;
        string? reconstructedPath = null;
        if (backup.Kind == DifferentialKind)
        {
            reconstructedPath = Path.Combine(Path.GetTempPath(), $"scdb-restore-{Guid.NewGuid():N}");
            ReconstructAsync(databaseName, backup.Id, reconstructedPath);
            restoreSource = reconstructedPath;
        }

        // Flush so the current file is a consistent rollback source before we touch anything.
        instance.Database.Flush();

        var rollbackPath = $"{target}.rollback-{Guid.NewGuid():N}";
        var rollbackCopied = false;

        try
        {
            await TenantBackupRestoreService.CopyDatabaseAsync(target, rollbackPath, isSingleFile, cancellationToken)
                .ConfigureAwait(false);
            rollbackCopied = true;

            await registry.UnregisterDatabaseRuntimeAsync(databaseName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            // Replace the live database with the backup, then reopen it with the original settings to validate.
            await TenantBackupRestoreService
                .ReplaceDatabaseAsync(restoreSource, target, isSingleFile, cancellationToken)
                .ConfigureAwait(false);
            await RegisterFromConfigurationAsync(configuration, databaseName, cancellationToken).ConfigureAwait(false);

            logger?.LogInformation(
                "Restored database '{Database}' from backup '{BackupId}' ({Bytes} bytes)",
                safeDatabaseName,
                safeBackupId,
                backup.SizeBytes);

            return new DatabaseRestoreInfo(databaseName, backup.Id, target, backup.SizeBytes, Validated: true, RolledBack: false);
        }
        catch (Exception)
        {
            if (rollbackCopied)
            {
                await TryRollbackRestoreAsync(configuration, databaseName, target, rollbackPath, isSingleFile, safeDatabaseName)
                    .ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            // DeleteDatabasePath is a no-op when the path does not exist (the copy may have failed before it was
            // created) and also removes a partially-copied rollback file/directory, so no guard is needed here.
            TenantBackupRestoreService.DeleteDatabasePath(rollbackPath);
            TryDeleteReconstructedPath(reconstructedPath);
        }
    }

    /// <summary>
    /// Best-effort rollback of a failed restore: reopen the pre-restore copy at <paramref name="rollbackPath"/> and
    /// re-register the database with its original configuration. A rollback failure is logged, never rethrown, so the
    /// original restore exception is the one the caller sees.
    /// </summary>
    private async Task TryRollbackRestoreAsync(
        DatabaseInstanceConfiguration configuration,
        string databaseName,
        string target,
        string rollbackPath,
        bool isSingleFile,
        string safeDatabaseName)
    {
        try
        {
            if (registry.DatabaseExists(databaseName))
            {
                await registry.UnregisterDatabaseRuntimeAsync(databaseName, cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }

            await TenantBackupRestoreService
                .ReplaceDatabaseAsync(rollbackPath, target, isSingleFile, CancellationToken.None)
                .ConfigureAwait(false);
            await RegisterFromConfigurationAsync(configuration, databaseName, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            logger?.LogError(rollbackEx, "Rollback of database '{Database}' also failed", safeDatabaseName);
        }
    }

    /// <summary>
    /// Deletes a reconstructed differential's temporary full file/directory. Best-effort: a leftover temp path is
    /// harmless (the restore itself already succeeded or rolled back), so an I/O failure is swallowed.
    /// </summary>
    private static void TryDeleteReconstructedPath(string? reconstructedPath)
    {
        if (reconstructedPath is null)
        {
            return;
        }

        try
        {
            if (Directory.Exists(reconstructedPath))
            {
                Directory.Delete(reconstructedPath, recursive: true);
            }
            else if (File.Exists(reconstructedPath))
            {
                File.Delete(reconstructedPath);
            }
        }
        catch (IOException)
        {
            // A leftover temp path is harmless; the restore itself already succeeded or rolled back.
        }
    }

    private Task RegisterFromConfigurationAsync(
        DatabaseInstanceConfiguration configuration,
        string databaseName,
        CancellationToken cancellationToken) =>
        registry.RegisterDatabaseRuntimeAsync(
            databaseName,
            configuration.DatabasePath,
            configuration.StorageMode,
            configuration.ConnectionPoolSize,
            configuration.EncryptionEnabled,
            configuration.EncryptionMasterPassword,
            configuration.EncryptionKeyFile,
            cancellationToken);

    /// <summary>
    /// Reads every manifest under a backup root, adding the ones that match the optional database filter.
    /// </summary>
    /// <param name="root">The backup root of one data directory.</param>
    /// <param name="databaseName">An optional database filter.</param>
    /// <param name="backups">The list to add to.</param>
    private static void ReadManifests(string root, string? databaseName, List<DatabaseBackupInfo> backups)
    {
        foreach (var manifestPath in Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories))
        {
            DatabaseBackupInfo? info;
            try
            {
                info = JsonSerializer.Deserialize<DatabaseBackupInfo>(File.ReadAllText(manifestPath), ManifestOptions);
            }
            catch (JsonException)
            {
                // A half-written or hand-edited manifest is skipped, never guessed at.
                continue;
            }

            if (info is null || !Matches(info, databaseName))
            {
                continue;
            }

            backups.Add(info);
        }
    }

    private static bool Matches(DatabaseBackupInfo info, string? databaseName) =>
        string.IsNullOrWhiteSpace(databaseName) ||
        info.Database.Equals(databaseName.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The backup root: the database's <em>parent</em> directory plus <c>backups</c>. The database name is deliberately
    /// not part of the path — it comes from a request, and a caller-controlled segment in a filesystem path is what
    /// CodeQL <c>cs/path-injection</c> and Sonar <c>S2083</c> report. Every backup carries its database in the manifest.
    /// </summary>
    /// <param name="databasePath">The hosted database's path, from configuration.</param>
    /// <returns>The absolute backup root.</returns>
    private static string BackupRoot(string databasePath)
    {
        var full = Path.GetFullPath(databasePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var parent = Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
        return Path.Combine(parent, "backups");
    }

    /// <summary>
    /// Resolves both paths and proves the candidate stays inside the root, throwing before any I/O happens otherwise.
    /// <para>
    /// This is the defence-in-depth check the tenant backup service already uses, applied before the first filesystem
    /// call so a path can never escape the backup root even if a caller-controlled segment is ever reintroduced.
    /// </para>
    /// </summary>
    /// <param name="root">The directory every backup path has to stay inside.</param>
    /// <param name="candidate">The path about to be created or written.</param>
    /// <exception cref="InvalidOperationException">The candidate resolves outside the root.</exception>
    private static void EnsureWithinRoot(string root, string candidate)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var normalizedCandidate = Path.GetFullPath(candidate);

        if (!normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The path '{candidate}' resolves outside the backup root '{root}'.");
        }
    }

    /// <summary>
    /// Copies a database path through the reviewed helper the tenant backup service already uses, so the server
    /// assembly has exactly one implementation of "copy a configured database path" (and one place the analysis has
    /// already reviewed). The layout is derived from the path, never probed, and the copied byte count is returned so
    /// the manifest size is the copy's own total rather than a second filesystem sweep.
    /// </summary>
    /// <param name="source">The configured database path.</param>
    /// <param name="target">The destination inside the validated backup root.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The total number of bytes copied.</returns>
    private static Task<long> CopyAsync(string source, string target, CancellationToken cancellationToken) =>
        TenantBackupRestoreService.CopyDatabaseAsync(
            source,
            target,
            TenantBackupRestoreService.IsSingleFile(source),
            cancellationToken);
}
