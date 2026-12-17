// <copyright file="DatabaseBackupService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Tenancy;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>One backup of a hosted database (issues #572, #612).</summary>
/// <param name="Id">The backup id (also its directory name, e.g. <c>20261206T081500123Z-full</c>).</param>
/// <param name="Database">The database that was backed up.</param>
/// <param name="Kind">The backup kind: <c>full</c>, <c>differential</c> or <c>incremental</c>.</param>
/// <param name="CreatedUtc">When it was taken.</param>
/// <param name="SizeBytes">Size of the copied database on disk (for a delta, the bytes the delta stores).</param>
/// <param name="Path">Absolute path of the copied database file or directory (for a delta, the delta directory).</param>
/// <param name="BaseId">For a delta, the backup it is based on — a full for a differential, any backup for an
/// incremental; <c>null</c> for a full.</param>
/// <param name="ContentSha256">
/// Lower-case hex SHA-256 of the backup's payload files (everything under the backup's own directory except
/// <c>manifest.json</c>), or <c>null</c> for a manifest written before audit #10. See
/// <see cref="DatabaseBackupService.ComputeContentSha256"/> for the exact byte layout; restore verifies it before
/// anything touches the live database.
/// </param>
public sealed record DatabaseBackupInfo(
    string Id,
    string Database,
    string Kind,
    DateTimeOffset CreatedUtc,
    long SizeBytes,
    string Path,
    string? BaseId = null,
    string? ContentSha256 = null);

/// <summary>Result of restoring a full backup into a hosted database (issue #572, restore slice).</summary>
/// <param name="Database">The database that was restored.</param>
/// <param name="BackupId">The backup it was restored from.</param>
/// <param name="RestoredPath">The live database path the backup was copied over.</param>
/// <param name="BytesRestored">Bytes copied from the backup.</param>
/// <param name="Validated">Whether the restored database reopened for validation.</param>
/// <param name="RolledBack">Whether the pre-restore database was put back after a failure.</param>
/// <param name="ChecksumVerified">
/// Whether every backup in the restore's chain carried a payload checksum and it matched before the live database
/// was touched (audit #10). <c>false</c> for a legacy manifest without a checksum: such a backup still restores as
/// it did before.
/// </param>
public sealed record DatabaseRestoreInfo(
    string Database,
    string BackupId,
    string RestoredPath,
    long BytesRestored,
    bool Validated,
    bool RolledBack,
    bool ChecksumVerified = false);

/// <summary>Outcome of verifying a backup (audit #10, roadmap v2.4 "checksum + test-restore").</summary>
/// <param name="Database">The database the backup belongs to.</param>
/// <param name="BackupId">The verified backup.</param>
/// <param name="Kind">The backup kind: <c>full</c>, <c>differential</c> or <c>incremental</c>.</param>
/// <param name="ChecksumPresent">Whether every backup in the chain carries a manifest checksum.</param>
/// <param name="ChecksumVerified">Whether every checksum was present and matched the stored payload.</param>
/// <param name="TestRestoreValidated">Whether the backup was restored to a temporary path and reopened read-only.</param>
public sealed record DatabaseBackupVerification(
    string Database,
    string BackupId,
    string Kind,
    bool ChecksumPresent,
    bool ChecksumVerified,
    bool TestRestoreValidated);

/// <summary>
/// A backup failed verification (audit #10): its stored payload no longer matches the SHA-256 recorded in the
/// manifest, or a test restore could not reopen it. Raised before a restore touches the live database, so a
/// corrupted backup leaves the hosted data exactly as it was.
/// </summary>
public sealed class BackupIntegrityException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="BackupIntegrityException"/> class.</summary>
    /// <param name="message">What failed verification.</param>
    public BackupIntegrityException(string message) : base(message) { }

    /// <summary>Initializes a new instance of the <see cref="BackupIntegrityException"/> class.</summary>
    /// <param name="message">What failed verification.</param>
    /// <param name="innerException">The failure behind the test-restore error, when there is one.</param>
    public BackupIntegrityException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Full backups of a hosted database, REST-first (issue #572: the server had no backup or restore management surface at
/// all, so a studio could not offer Operate › Backup).
/// <para>
/// The engine already exposes <c>IDatabase.Flush()</c> (WAL + metadata checkpoint) and the tenant service already
/// copies a database path, so a backup is: flush the live engine, copy its path, write a manifest next to it. Nothing
/// here reaches into the storage format.
/// </para>
/// <para>
/// <b>Scope:</b> <see cref="CreateAsync"/> (full), <see cref="CreateDifferentialAsync"/> (changed blocks since a full),
/// <see cref="CreateIncrementalAsync"/> (changed blocks since the previous backup of any kind), <see cref="List"/>,
/// <see cref="RestoreAsync"/> and <see cref="Prune"/> (issue #612). A delta chain is reconstructed by walking
/// <see cref="DatabaseBackupInfo.BaseId"/> up to a full, and <see cref="Prune"/> keeps every backup a retained backup
/// depends on, so retention can never strand a chain.
/// </para>
/// </summary>
public sealed class DatabaseBackupService(DatabaseRegistry registry, ILogger<DatabaseBackupService>? logger = null)
{
    /// <summary>The full backup kind.</summary>
    public const string FullKind = "full";

    /// <summary>The differential backup kind (changed blocks since a full).</summary>
    public const string DifferentialKind = "differential";

    /// <summary>The incremental backup kind (changed blocks since the previous backup of any kind).</summary>
    public const string IncrementalKind = "incremental";

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The manifest file name; the payload checksum excludes it (audit #10).</summary>
    private const string ManifestFileName = "manifest.json";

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

        // The layout comes from the live engine, never from the path extension: a directory database may well be
        // named `*.scdb` (the shipped smoke configuration is exactly that), and copying it as a file fails with
        // "access to the path is denied" — the same defect `RestoreAsync` was fixed for on #612.
        var sizeBytes = await CopyAsync(source, targetPath, instance.Layout == StorageLayout.SingleFile, cancellationToken)
            .ConfigureAwait(false);

        // Audit #10 (roadmap v2.4): record the payload's SHA-256 in the manifest so a later restore can prove the
        // stored bytes are the ones that were written before it touches the live database.
        var contentSha256 = ComputeContentSha256(target);
        var info = new DatabaseBackupInfo(
            id, databaseName, FullKind, DateTimeOffset.UtcNow, sizeBytes, targetPath, ContentSha256: contentSha256);
        await File
            .WriteAllTextAsync(Path.Combine(target, ManifestFileName), JsonSerializer.Serialize(info, ManifestOptions), cancellationToken)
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
    public Task<DatabaseBackupInfo> CreateDifferentialAsync(
        string databaseName,
        string baseBackupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBackupId);

        var baseBackup = ResolveBase(databaseName, baseBackupId, requireFullBase: true);
        return CreateDeltaAsync(databaseName, DifferentialKind, baseBackup, cancellationToken);
    }

    /// <summary>
    /// Takes an incremental backup: the blocks that changed since the previous backup of <em>any</em> kind, stored as a
    /// compact delta (issue #612). With <paramref name="baseBackupId"/> omitted the base is the newest backup of the
    /// database, so a scheduled or scripted caller does not have to remember it; a differential always measures against
    /// a full, an incremental against the previous step of the chain.
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="baseBackupId">The backup the delta is based on; <c>null</c> takes the newest backup.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new incremental backup (its <see cref="DatabaseBackupInfo.Path"/> is the delta directory).</returns>
    /// <exception cref="InvalidOperationException">The database has no backup yet, so there is no base for a delta.</exception>
    public Task<DatabaseBackupInfo> CreateIncrementalAsync(
        string databaseName,
        string? baseBackupId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);

        var baseBackup = ResolveBase(databaseName, baseBackupId, requireFullBase: false);
        return CreateDeltaAsync(databaseName, IncrementalKind, baseBackup, cancellationToken);
    }

    /// <summary>
    /// Takes a delta of <paramref name="kind"/> against <paramref name="baseBackup"/>: flush the live engine, compute the
    /// changed blocks of the current database against the base backup's copy, and write a manifest that records the base.
    /// Differential and incremental differ only in which base they are handed, so they share this implementation.
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="kind">The delta kind (<see cref="DifferentialKind"/> or <see cref="IncrementalKind"/>).</param>
    /// <param name="baseBackup">The backup the delta is based on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new backup.</returns>
    private async Task<DatabaseBackupInfo> CreateDeltaAsync(
        string databaseName,
        string kind,
        DatabaseBackupInfo baseBackup,
        CancellationToken cancellationToken)
    {
        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");
        var source = instance.Configuration.DatabasePath;

        instance.Database.Flush();

        var id = $"{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}-{kind}-{Guid.NewGuid().ToString("N")[..8]}";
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

        var contentSha256 = ComputeContentSha256(target);
        var info = new DatabaseBackupInfo(
            id, databaseName, kind, DateTimeOffset.UtcNow, sizeBytes, target, BaseId: baseBackup.Id, ContentSha256: contentSha256);
        await File
            .WriteAllTextAsync(Path.Combine(target, ManifestFileName), JsonSerializer.Serialize(info, ManifestOptions), cancellationToken)
            .ConfigureAwait(false);

        return info;
    }

    /// <summary>
    /// Resolves the backup a delta is measured against: the named one, or — when <paramref name="baseBackupId"/> is
    /// <c>null</c> — the newest backup of the database. A differential must land on a full backup; an incremental may
    /// land on any backup, which is what makes it a chain.
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="baseBackupId">The requested base, or <c>null</c> for the newest backup.</param>
    /// <param name="requireFullBase">Whether the base must be a full backup.</param>
    /// <returns>The resolved base backup.</returns>
    /// <exception cref="InvalidOperationException">The base is missing, or is not a full where that is required.</exception>
    private DatabaseBackupInfo ResolveBase(string databaseName, string? baseBackupId, bool requireFullBase)
    {
        var backups = List(databaseName);

        if (string.IsNullOrWhiteSpace(baseBackupId))
        {
            return backups.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"Database '{databaseName}' has no backup yet, so there is no base for a delta. Take a full backup first.");
        }

        var baseBackup = backups.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, baseBackupId, StringComparison.OrdinalIgnoreCase)
            && (!requireFullBase || candidate.Kind == FullKind));

        if (baseBackup is null)
        {
            throw new InvalidOperationException(requireFullBase
                ? $"Base full backup '{baseBackupId}' was not found for database '{databaseName}'."
                : $"Base backup '{baseBackupId}' was not found for database '{databaseName}'.");
        }

        return baseBackup;
    }

    /// <summary>
    /// Reconstructs a delta backup into a full database file or directory for restore (issue #612). A differential is
    /// one step from its full base; an incremental is a link in a chain, so the chain is walked up to the full and every
    /// delta is applied in order, each step's output becoming the next step's base.
    /// </summary>
    /// <param name="databaseName">The hosted database.</param>
    /// <param name="backupId">The differential or incremental backup id.</param>
    /// <param name="outputPath">Where to write the reconstructed database (file or directory, matching the layout).</param>
    /// <returns><paramref name="outputPath"/>.</returns>
    /// <exception cref="InvalidOperationException">The backup is a full, or a link in its chain is missing.</exception>
    public string ReconstructAsync(string databaseName, string backupId, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var backups = List(databaseName);
        var backup = backups.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, backupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Backup '{backupId}' was not found for database '{databaseName}'.");

        if (backup.Kind == FullKind)
        {
            throw new InvalidOperationException($"Backup '{backupId}' is a full backup; restore it directly instead of reconstructing it.");
        }

        // Audit #10: prove the stored payload (base full plus every delta) before reconstructing anything.
        VerifyBackupChain(backups, backup, out _);
        return ReconstructCore(backups, backup, outputPath);
    }

    /// <summary>
    /// Reconstructs the verified chain of <paramref name="backup"/> into <paramref name="outputPath"/> without
    /// re-reading the manifest list or re-verifying the checksums; the public <see cref="ReconstructAsync"/> and
    /// <see cref="RestoreAsync"/> call <see cref="VerifyBackupChain"/> first.
    /// </summary>
    /// <param name="backups">The database's backups, as <see cref="List"/> returned them.</param>
    /// <param name="backup">The delta backup to reconstruct.</param>
    /// <param name="outputPath">Where to write the reconstructed database (file or directory, matching the layout).</param>
    /// <returns><paramref name="outputPath"/>.</returns>
    private static string ReconstructCore(
        IReadOnlyList<DatabaseBackupInfo> backups,
        DatabaseBackupInfo backup,
        string outputPath)
    {
        var chain = ResolveChain(backups, backup);

        // Every step turns the previous full into the next one; only the last step writes to the caller's path.
        var working = chain[0].Path;
        List<string> intermediatePaths = [];
        try
        {
            for (var index = 1; index < chain.Count; index++)
            {
                var stepPath = index == chain.Count - 1
                    ? outputPath
                    : Path.Combine(Path.GetTempPath(), $"scdb-chain-{Guid.NewGuid():N}-{index}");

                ApplyDelta(chain[index], working, stepPath);

                if (index < chain.Count - 1)
                {
                    intermediatePaths.Add(stepPath);
                }

                working = stepPath;
            }
        }
        finally
        {
            foreach (var intermediate in intermediatePaths)
            {
                TryDeleteReconstructedPath(intermediate);
            }
        }

        return outputPath;
    }

    /// <summary>
    /// Resolves a delta's restore chain: the full backup it descends from followed by every delta up to and including
    /// <paramref name="backup"/>, oldest first. A missing link or a cycle is reported instead of producing a silently
    /// wrong reconstruction.
    /// </summary>
    /// <param name="backups">The database's backups, as <see cref="List"/> returned them.</param>
    /// <param name="backup">The delta whose chain is wanted.</param>
    /// <returns>The chain, oldest first; its first element is a full backup.</returns>
    /// <exception cref="InvalidOperationException">A link is missing, or the chain loops.</exception>
    private static List<DatabaseBackupInfo> ResolveChain(IReadOnlyList<DatabaseBackupInfo> backups, DatabaseBackupInfo backup)
    {
        List<DatabaseBackupInfo> chain = [backup];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase) { backup.Id };
        var current = backup;

        while (current.Kind != FullKind)
        {
            if (string.IsNullOrWhiteSpace(current.BaseId))
            {
                throw new InvalidOperationException(
                    $"Backup '{current.Id}' is a '{current.Kind}' without a recorded base, so '{backup.Id}' cannot be reconstructed.");
            }

            if (!seen.Add(current.BaseId))
            {
                throw new InvalidOperationException(
                    $"The backup chain of '{backup.Id}' loops at '{current.BaseId}', so it cannot be reconstructed.");
            }

            var baseBackup = backups.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, current.BaseId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"Base backup '{current.BaseId}' for '{current.Id}' is missing, so '{backup.Id}' cannot be reconstructed.");

            chain.Add(baseBackup);
            current = baseBackup;
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// Applies one delta to the full state produced by the previous step. A directory delta carries a
    /// <c>files.json</c>; a single-file delta is one <c>database.delta</c>.
    /// </summary>
    /// <param name="delta">The delta backup.</param>
    /// <param name="basePath">The full file or directory the delta was computed against.</param>
    /// <param name="outputPath">Where to write the reconstructed state.</param>
    private static void ApplyDelta(DatabaseBackupInfo delta, string basePath, string outputPath)
    {
        if (File.Exists(Path.Combine(delta.Path, "files.json")))
        {
            DirectoryBackupDelta.Apply(basePath, delta.Path, outputPath);
        }
        else
        {
            BinaryDelta.Apply(basePath, Path.Combine(delta.Path, "database.delta"), outputPath);
        }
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

        // Newest first. Two backups can share a millisecond (a script taking a full and its differential back to
        // back), so the id breaks the tie: `List` then returns the same order on every call, which the retention
        // window and "the newest backup" as an incremental's default base both depend on.
        backups.Sort(static (left, right) =>
        {
            var byTime = right.CreatedUtc.CompareTo(left.CreatedUtc);
            return byTime != 0 ? byTime : string.CompareOrdinal(right.Id, left.Id);
        });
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

        var backups = List(databaseName);
        if (backups.Count <= keep)
        {
            return [];
        }

        // Retention keeps the newest `keep` backups and every backup those depend on: deleting a chain's base would
        // leave a kept differential/incremental that can never be restored again.
        HashSet<string> retained = new(StringComparer.OrdinalIgnoreCase);
        foreach (var backup in backups.Take(keep))
        {
            AddChainIds(backups, backup, retained);
        }

        List<string> deleted = [];
        foreach (var stale in backups)
        {
            if (retained.Contains(stale.Id))
            {
                continue;
            }

            var directory = BackupDirectory(stale);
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
    /// The directory one backup owns: its manifest lives there, and retention deletes exactly that directory
    /// (issue #612). A full stores the copied database at <c>&lt;root&gt;/&lt;id&gt;/&lt;file&gt;</c>, so its directory is
    /// the path's parent — but a delta's <see cref="DatabaseBackupInfo.Path"/> <em>is</em> the delta directory, because a
    /// delta holds several files (<c>files.json</c> + the delta tree, or <c>database.delta</c>). Reading
    /// <c>GetDirectoryName</c> on a delta used to return the backup root, which the containment check then rejected, so
    /// retention could never delete a delta.
    /// </summary>
    /// <param name="backup">The backup whose directory is wanted.</param>
    /// <returns>The backup's own directory, or <c>null</c> when the path has no parent.</returns>
    private static string? BackupDirectory(DatabaseBackupInfo backup)
    {
        if (File.Exists(Path.Combine(backup.Path, ManifestFileName)))
        {
            return backup.Path;
        }

        return Path.GetDirectoryName(backup.Path);
    }

    /// <summary>
    /// Adds <paramref name="backup"/> and every backup it descends from to <paramref name="ids"/> (issue #612). Used by
    /// retention so a kept delta keeps its base chain; the loop stops on a repeated id, so a hand-edited manifest that
    /// points in a circle cannot spin here.
    /// </summary>
    /// <param name="backups">The database's backups.</param>
    /// <param name="backup">The backup to walk up from.</param>
    /// <param name="ids">The set of ids that must survive retention.</param>
    private static void AddChainIds(
        IReadOnlyList<DatabaseBackupInfo> backups,
        DatabaseBackupInfo backup,
        HashSet<string> ids)
    {
        var current = backup;
        while (ids.Add(current.Id))
        {
            if (current.Kind == FullKind || string.IsNullOrWhiteSpace(current.BaseId))
            {
                return;
            }

            var baseBackup = backups.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, current.BaseId, StringComparison.OrdinalIgnoreCase));

            if (baseBackup is null)
            {
                return;
            }

            current = baseBackup;
        }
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

        var safeDatabaseName = LogText.OneLine(databaseName);
        var safeBackupId = LogText.OneLine(backupId);

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");

        var backups = List(databaseName);
        var backup = backups
            .FirstOrDefault(candidate => string.Equals(candidate.Id, backupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Backup '{backupId}' was not found for database '{databaseName}'.");

        // Audit #10: verify the stored payload (and, for a delta, every link of its chain) BEFORE anything touches
        // the live database — a corrupted backup is refused while the hosted data is still untouched.
        var checksumVerified = VerifyBackupChain(backups, backup, out _);

        var configuration = instance.Configuration;
        var target = configuration.DatabasePath;
        // Issue #612: use the instance's authoritative layout, not the `.scdb` extension — a directory database
        // named `*.scdb` must be copied/replaced as a directory, or restore misroutes it as a single file.
        var isSingleFile = instance.Layout == StorageLayout.SingleFile;

        // Issue #612: a differential or an incremental is a delta; reconstruct it (walking its chain up to the full)
        // to a full file/directory first, then restore that.
        var restoreSource = backup.Path;
        string? reconstructedPath = null;
        if (backup.Kind != FullKind)
        {
            reconstructedPath = Path.Combine(Path.GetTempPath(), $"scdb-restore-{Guid.NewGuid():N}");
            ReconstructCore(backups, backup, reconstructedPath);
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

            return new DatabaseRestoreInfo(
                databaseName,
                backup.Id,
                target,
                backup.SizeBytes,
                Validated: true,
                RolledBack: false,
                ChecksumVerified: checksumVerified);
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
    /// Verifies a backup's integrity (audit #10, roadmap v2.4 "checksum + test-restore"): checks the SHA-256 of the
    /// stored payload — and of every link of a delta's chain — and, unless <paramref name="testRestore"/> is
    /// <see langword="false"/>, restores the backup into a temporary path and opens it read-only to prove the
    /// restored database is readable. Never touches the live database.
    /// </summary>
    /// <param name="databaseName">The hosted database the backup belongs to.</param>
    /// <param name="backupId">The backup id (from <see cref="List"/>).</param>
    /// <param name="testRestore">Whether to also perform the temporary test restore; defaults to <see langword="true"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The verification facts.</returns>
    /// <exception cref="BackupIntegrityException">The payload checksum does not match, or the test restore did not reopen.</exception>
    /// <exception cref="InvalidOperationException">The database is not hosted, or the backup is not found for it.</exception>
    public async Task<DatabaseBackupVerification> VerifyAsync(
        string databaseName,
        string backupId,
        bool testRestore = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);

        var instance = registry.GetDatabase(databaseName)
            ?? throw new InvalidOperationException($"Database '{databaseName}' is not hosted.");

        var backups = List(databaseName);
        var backup = backups
            .FirstOrDefault(candidate => string.Equals(candidate.Id, backupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Backup '{backupId}' was not found for database '{databaseName}'.");

        var checksumVerified = VerifyBackupChain(backups, backup, out var checksumPresent);

        var testRestoreValidated = false;
        if (testRestore)
        {
            await TestRestoreAsync(instance, backups, backup, cancellationToken).ConfigureAwait(false);
            testRestoreValidated = true;
        }

        return new DatabaseBackupVerification(
            databaseName,
            backup.Id,
            backup.Kind,
            checksumPresent,
            checksumVerified,
            testRestoreValidated);
    }

    /// <summary>
    /// Restores a backup into a temporary path — a copy for a full, a chain reconstruction for a delta — and opens
    /// it read-only with the live database's settings, proving the stored backup actually restores to a readable
    /// database. A failure is reported as <see cref="BackupIntegrityException"/>; the live database is never
    /// touched and the temporary path is always removed (audit #10).
    /// </summary>
    /// <param name="instance">The live hosted database instance whose layout and encryption settings are reused.</param>
    /// <param name="backups">The database's backups, as <see cref="List"/> returned them.</param>
    /// <param name="backup">The backup to test-restore.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task TestRestoreAsync(
        DatabaseInstance instance,
        IReadOnlyList<DatabaseBackupInfo> backups,
        DatabaseBackupInfo backup,
        CancellationToken cancellationToken)
    {
        var isSingleFile = instance.Layout == StorageLayout.SingleFile;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scdb-verify-{Guid.NewGuid():N}");
        var stagedPath = Path.Combine(tempRoot, isSingleFile ? "verify-database.scdb" : "verify-database");
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (backup.Kind == FullKind)
            {
                await TenantBackupRestoreService.CopyDatabaseAsync(backup.Path, stagedPath, isSingleFile, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                ReconstructCore(backups, backup, stagedPath);
            }

            var live = instance.Configuration;
            var validationConfiguration = new DatabaseInstanceConfiguration
            {
                Name = $"verify-{Guid.NewGuid():N}",
                DatabasePath = stagedPath,
                StorageMode = isSingleFile ? StorageModeNames.SingleFile : StorageModeNames.Directory,
                ConnectionPoolSize = 1,
                EncryptionEnabled = live.EncryptionEnabled,
                EncryptionKeyFile = live.EncryptionKeyFile,
                EncryptionMasterPassword = live.EncryptionMasterPassword,
                IsReadOnly = true,
            };

            await using var validation = new DatabaseInstance(
                validationConfiguration,
                (ILogger?)logger ?? NullLogger.Instance);
            await validation.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not BackupIntegrityException)
        {
            throw new BackupIntegrityException($"Backup '{backup.Id}' failed test restore: {ex.Message}", ex);
        }
        finally
        {
            TryDeleteReconstructedPath(tempRoot);
        }
    }

    /// <summary>
    /// Verifies the payload checksums of <paramref name="backup"/> and — for a delta — every link of its chain
    /// (audit #10). A manifest without a checksum (written before audit #10) keeps the previous behaviour and is
    /// reported through <paramref name="checksumPresent"/>; a payload that does not match its checksum throws
    /// <see cref="BackupIntegrityException"/> before anything else happens.
    /// </summary>
    /// <param name="backups">The database's backups, as <see cref="List"/> returned them.</param>
    /// <param name="backup">The backup to verify.</param>
    /// <param name="checksumPresent">Whether every backup in the chain carried a manifest checksum.</param>
    /// <returns>Whether every checksum was present and matched (false when a legacy manifest had none).</returns>
    private static bool VerifyBackupChain(
        IReadOnlyList<DatabaseBackupInfo> backups,
        DatabaseBackupInfo backup,
        out bool checksumPresent)
    {
        IReadOnlyList<DatabaseBackupInfo> chain = backup.Kind == FullKind ? [backup] : ResolveChain(backups, backup);
        var allPresent = true;
        foreach (var member in chain)
        {
            if (string.IsNullOrWhiteSpace(member.ContentSha256))
            {
                allPresent = false;
                continue;
            }

            var directory = BackupDirectory(member);
            if (directory is null || !Directory.Exists(directory))
            {
                throw new BackupIntegrityException(
                    $"Backup '{member.Id}' failed integrity verification: its payload directory is missing.");
            }

            var actual = ComputeContentSha256(directory);
            if (!string.Equals(actual, member.ContentSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new BackupIntegrityException(
                    $"Backup '{member.Id}' failed integrity verification: the payload checksum does not match the manifest " +
                    $"(expected {member.ContentSha256}, computed {actual}).");
            }
        }

        checksumPresent = allPresent;
        return allPresent;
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
        foreach (var manifestPath in Directory.EnumerateFiles(root, ManifestFileName, SearchOption.AllDirectories))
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
    /// Computes the manifest's payload checksum (audit #10): SHA-256 over every file under
    /// <paramref name="backupDirectory"/> except <c>manifest.json</c>, ordered by the file's normalized relative
    /// path (ordinal). Each file contributes its UTF-8 relative path (with <c>/</c> separators), a zero byte, its
    /// length as an 8-byte little-endian integer, and the SHA-256 of its bytes — so a renamed file, an added or
    /// removed file, and one changed byte all change the digest.
    /// </summary>
    /// <param name="backupDirectory">The backup's own directory (the directory that holds its manifest).</param>
    /// <returns>The lower-case hex SHA-256.</returns>
    internal static string ComputeContentSha256(string backupDirectory)
    {
        var files = new List<(string FullPath, string RelativePath)>();
        foreach (var path in Directory.EnumerateFiles(backupDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(backupDirectory, path).Replace('\\', '/');
            if (!string.Equals(relativePath, ManifestFileName, StringComparison.Ordinal))
            {
                files.Add((path, relativePath));
            }
        }

        files.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        var separator = new byte[1];
        foreach (var (fullPath, relativePath) in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relativePath));
            hash.AppendData(separator);
            BinaryPrimitives.WriteInt64LittleEndian(length, new FileInfo(fullPath).Length);
            hash.AppendData(length);
            using var stream = File.OpenRead(fullPath);
            hash.AppendData(SHA256.HashData(stream));
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Copies a database path through the reviewed helper the tenant backup service already uses, so the server
    /// assembly has exactly one implementation of "copy a configured database path" (and one place the analysis has
    /// already reviewed). The caller passes the layout the live engine reported, never a guess from the extension, and
    /// the copied byte count is returned so the manifest size is the copy's own total rather than a second sweep.
    /// </summary>
    /// <param name="source">The configured database path.</param>
    /// <param name="target">The destination inside the validated backup root.</param>
    /// <param name="isSingleFile">Whether the live engine stores this database as one file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The total number of bytes copied.</returns>
    private static Task<long> CopyAsync(string source, string target, bool isSingleFile, CancellationToken cancellationToken) =>
        TenantBackupRestoreService.CopyDatabaseAsync(source, target, isSingleFile, cancellationToken);
}
