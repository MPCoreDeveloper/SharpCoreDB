// <copyright file="DatabaseFactory.Backup.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System;
using System.IO;
using SharpCoreDB.Interfaces;

/// <summary>
/// How a backup produces its copy (issue #660). The two modes give different guarantees, so the name of the mode is
/// part of the contract — a "backup" that is silently a logical copy is acceptable, a "snapshot" that is silently
/// inconsistent is not.
/// </summary>
public enum BackupMode
{
    /// <summary>
    /// A <b>logical</b> copy: the schema is replayed as DDL, the rows are copied with SQL and the catalogue (views,
    /// indexes, procedures, CHECK constraints, the user store) is replayed. The output is a new, portable,
    /// constraint-checked database that may use a different master password and a different storage layout. Cost is
    /// O(rows), and it needs both master passwords. Works for directory → <c>.scdb</c>, <c>.scdb</c> → directory and
    /// within one layout.
    /// </summary>
    LogicalCopy = 0,

    /// <summary>
    /// A <b>file snapshot</b> of a matching layout: the <c>.scdb</c> file is copied verbatim, under an exclusive handle
    /// on the source, so the copy is consistent by construction. It is refused while another handle has the database
    /// open, and it is refused for the directory layout.
    /// </summary>
    Snapshot = 1,
}

/// <summary>
/// The outcome of <see cref="DatabaseFactory.CreateBackup(string, string, string, string, BackupMode, DatabaseConfig?, DatabaseOptions?)"/>
/// (issue #660).
/// </summary>
/// <param name="Success">Whether a complete backup was produced. On <see langword="false"/> the target was removed and nothing was changed.</param>
/// <param name="ErrorMessage">Why the backup failed, or <see langword="null"/> on success.</param>
/// <param name="TargetPath">The full path of the produced backup, or <see langword="null"/> when nothing was produced.</param>
/// <param name="TablesCopied">How many tables a logical copy created; <c>0</c> for a snapshot, which copies the file verbatim and enumerates nothing.</param>
/// <param name="RowsCopied">How many rows a logical copy inserted; <c>0</c> for a snapshot.</param>
public sealed record BackupResult(
    bool Success,
    string? ErrorMessage,
    string? TargetPath,
    int TablesCopied,
    long RowsCopied);

/// <summary>
/// A public backup API for the <b>embedded</b> engine, for both storage layouts (issue #660).
/// <para>
/// The server has owned the backup story since 2.3.7 (<c>StartBackup</c>/<c>ListBackups</c>/<c>RestoreBackup</c>,
/// deltas in 2.3.12); an in-process database could only be backed up by copying files, with no stated guarantee
/// about consistency while the engine held the file open. This is the embedded counterpart — the SQLite
/// <c>VACUUM INTO</c> / <c>sqlite3_backup_*</c> story — and it deliberately does <b>not</b> grow a second copy engine:
/// <see cref="BackupMode.LogicalCopy"/> is <see cref="LogicalDatabaseCopy"/>, the code path the storage-format
/// conversion and the directory password rotation already ship.
/// </para>
/// <para>
/// Retention, scheduling and delta backups stay server-side (a library has no daemon to schedule in), and the
/// embedded equivalent of a restore is "open the backup", which needs no API.
/// </para>
/// </summary>
public partial class DatabaseFactory
{
    /// <summary>
    /// Backs up a database into a new one (issue #660).
    /// </summary>
    /// <param name="sourcePath">The database to back up — a directory or a <c>.scdb</c> file.</param>
    /// <param name="sourcePassword">Its current master password.</param>
    /// <param name="targetPath">
    /// Where the backup goes: a path ending in <c>.scdb</c> creates single-file storage, anything else creates a
    /// directory database. It must not exist yet.
    /// </param>
    /// <param name="targetPassword">The master password the backup is encrypted with (may differ from the source's).</param>
    /// <param name="mode">
    /// <see cref="BackupMode.LogicalCopy"/> (the default) or <see cref="BackupMode.Snapshot"/>. The mode names the
    /// guarantee: a snapshot is only produced when it can be made consistent, and is otherwise refused with a reason.
    /// </param>
    /// <param name="config">Optional database configuration used to resolve the storage modes.</param>
    /// <param name="options">Optional options for opening the source.</param>
    /// <returns>
    /// The result. A wrong source password, a missing source or an existing target leaves everything untouched and
    /// reports why — the rules <see cref="ChangePassword"/> and <see cref="LogicalDatabaseCopy"/> already follow.
    /// </returns>
    public BackupResult CreateBackup(
        string sourcePath,
        string sourcePassword,
        string targetPath,
        string targetPassword,
        BackupMode mode = BackupMode.LogicalCopy,
        DatabaseConfig? config = null,
        DatabaseOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPassword);

        var fullSource = Path.GetFullPath(sourcePath);
        var fullTarget = Path.GetFullPath(targetPath);

        if (!ExistsAsDatabase(fullSource))
        {
            return Failure($"The source database '{fullSource}' does not exist.");
        }

        if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            return Failure("The backup target is the source itself; a backup is written to a new path.");
        }

        if (TargetExists(fullTarget))
        {
            return Failure(
                $"The backup target '{fullTarget}' already exists. A backup fills a new path, so an existing database is never overwritten.");
        }

        return mode switch
        {
            BackupMode.LogicalCopy => this.CreateLogicalBackup(
                fullSource, sourcePassword, fullTarget, targetPassword, config, options),
            BackupMode.Snapshot => CreateSnapshotBackup(fullSource, fullTarget),
            _ => Failure($"Unknown backup mode '{mode}'. Use LogicalCopy or Snapshot."),
        };
    }

    /// <summary>
    /// Backs up a database this caller already holds open (issue #660) — the <c>SqliteConnection.BackupDatabase</c>
    /// shape, so a caller never has to know the database path. The copy is always a
    /// <see cref="BackupMode.LogicalCopy"/>: a live handle cannot be snapshotted consistently, so the honest mode is
    /// the one that reads through the engine.
    /// </summary>
    /// <param name="source">The open database to copy from.</param>
    /// <param name="targetPath">Where the backup goes; it must not exist yet.</param>
    /// <param name="targetPassword">The master password the backup is encrypted with.</param>
    /// <param name="config">Optional database configuration used to resolve the target's storage mode.</param>
    /// <param name="options">Optional options for opening the target.</param>
    /// <returns>The result; on failure the target is removed and nothing was changed.</returns>
    public BackupResult CreateBackup(
        IDatabase source,
        string targetPath,
        string targetPassword,
        DatabaseConfig? config = null,
        DatabaseOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPassword);

        var fullTarget = Path.GetFullPath(targetPath);
        if (TargetExists(fullTarget))
        {
            return Failure(
                $"The backup target '{fullTarget}' already exists. A backup fills a new path, so an existing database is never overwritten.");
        }

        return this.CopyInto(source, fullTarget, targetPassword, config, options);
    }

    /// <summary>Opens the source with the caller's password and copies it into a fresh target.</summary>
    private BackupResult CreateLogicalBackup(
        string sourcePath,
        string sourcePassword,
        string targetPath,
        string targetPassword,
        DatabaseConfig? config,
        DatabaseOptions? options)
    {
        var sourceOptions = options ?? DetectStorageMode(sourcePath, config);
        sourceOptions.EncryptionPassword = sourcePassword;

        IDatabase? source = null;
        try
        {
            source = this.CreateWithOptions(sourcePath, sourcePassword, sourceOptions);
        }
        catch (Exception exception)
        {
            return Failure($"The source database could not be opened with the given password: {exception.Message}");
        }

        try
        {
            return this.CopyInto(source, targetPath, targetPassword, config, options);
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }
    }

    /// <summary>Creates the target and replays the source into it, removing the target again on any failure.</summary>
    private BackupResult CopyInto(
        IDatabase source,
        string targetPath,
        string targetPassword,
        DatabaseConfig? config,
        DatabaseOptions? options)
    {
        IDatabase? target = null;
        try
        {
            var targetOptions = options ?? DetectStorageMode(targetPath, config);
            targetOptions.IsReadOnly = false;
            target = this.CreateWithOptions(targetPath, targetPassword, targetOptions);

            var statistics = LogicalDatabaseCopy.Copy(source, target);
            return new BackupResult(true, null, Path.GetFullPath(targetPath), statistics.Tables, statistics.Rows);
        }
        catch (Exception exception)
        {
            // A failed backup modifies nothing: the half-written target is removed before the reason is returned.
            (target as IDisposable)?.Dispose();
            target = null;
            DeleteTarget(targetPath);
            return Failure($"The backup failed and its target was removed: {exception.Message}");
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Copies a <c>.scdb</c> file verbatim under an exclusive handle on the source, or refuses with the reason.
    /// </summary>
    private static BackupResult CreateSnapshotBackup(string sourcePath, string targetPath)
    {
        if (!IsSingleFilePath(sourcePath))
        {
            return Failure(
                "A directory database cannot be snapshotted consistently: the engine keeps no whole-database handle to "
                + "serialize against, so a file copy could capture a write in progress. Use BackupMode.LogicalCopy (the "
                + "default), which reads through the engine and is consistent by construction.");
        }

        if (!IsSingleFilePath(targetPath))
        {
            return Failure(
                "A snapshot keeps the storage layout, so the target of a .scdb snapshot must also end in .scdb. Use "
                + "BackupMode.LogicalCopy to convert to the directory layout.");
        }

        FileStream exclusive;
        try
        {
            // The engine holds the .scdb file with FileShare.None, so this fails exactly when the database is open —
            // which is the only guarantee that makes a raw file copy honest.
            exclusive = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (IOException)
        {
            return Failure(
                "The database is open by another handle, so a consistent snapshot cannot be guaranteed. Close it first, "
                + "or use BackupMode.LogicalCopy, which also works for a live handle.");
        }
        catch (UnauthorizedAccessException exception)
        {
            return Failure($"The database file could not be read for a snapshot: {exception.Message}");
        }

        var temporaryPath = targetPath + ".snapshot-" + Guid.NewGuid().ToString("N");
        using (exclusive)
        {
            try
            {
                using (var destination = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    exclusive.CopyTo(destination);
                }

                File.Move(temporaryPath, targetPath);
                return new BackupResult(true, null, Path.GetFullPath(targetPath), 0, 0);
            }
            catch (Exception exception)
            {
                TryDeleteFile(temporaryPath);
                TryDeleteFile(targetPath);
                return Failure($"The snapshot failed and its target was removed: {exception.Message}");
            }
        }
    }

    private static BackupResult Failure(string reason) => new(false, reason, null, 0, 0);

    /// <summary>True when the path is an existing database file or an existing directory.</summary>
    private static bool ExistsAsDatabase(string path) =>
        File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// True when a backup may not be written there: an existing file or directory is never overwritten, so a failed or
    /// mistaken backup cannot destroy what is already there.
    /// </summary>
    private static bool TargetExists(string path) =>
        File.Exists(path) || Directory.Exists(path);

    private static void DeleteTarget(string path)
    {
        TryDeleteFile(path);
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort: a leftover temp directory is not worth hiding the real result for.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort, as above.
        }
    }
}

