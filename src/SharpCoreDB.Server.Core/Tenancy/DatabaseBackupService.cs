// <copyright file="DatabaseBackupService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Tenancy;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One full backup of a hosted database (issue #572).</summary>
/// <param name="Id">The backup id (also its directory name, e.g. <c>20261206T081500123Z-full</c>).</param>
/// <param name="Database">The database that was backed up.</param>
/// <param name="Kind">The backup kind; only <c>full</c> exists in this slice.</param>
/// <param name="CreatedUtc">When it was taken.</param>
/// <param name="SizeBytes">Size of the copied database on disk.</param>
/// <param name="Path">Absolute path of the copied database file or directory.</param>
public sealed record DatabaseBackupInfo(
    string Id,
    string Database,
    string Kind,
    DateTimeOffset CreatedUtc,
    long SizeBytes,
    string Path);

/// <summary>
/// Full backups of a hosted database, REST-first (issue #572: the server had no backup or restore management surface at
/// all, so a studio could not offer Operate › Backup).
/// <para>
/// The engine already exposes <c>IDatabase.Flush()</c> (WAL + metadata checkpoint) and the tenant service already
/// copies a database path, so a backup is: flush the live engine, copy its path, write a manifest next to it. Nothing
/// here reaches into the storage format.
/// </para>
/// <para>
/// <b>Scope of this slice:</b> <see cref="CreateAsync"/> and <see cref="List"/>. Restore, scheduling, incremental and
/// differential backups are <b>not</b> implemented, which is why #572 stays open.
/// </para>
/// </summary>
public sealed class DatabaseBackupService(DatabaseRegistry registry)
{
    /// <summary>The only backup kind this slice produces.</summary>
    public const string FullKind = "full";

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
        var target = Path.Combine(BackupRoot(source), id);
        Directory.CreateDirectory(target);

        var targetPath = Path.Combine(target, fileName);
        await CopyAsync(source, targetPath, cancellationToken).ConfigureAwait(false);

        var info = new DatabaseBackupInfo(id, databaseName, FullKind, DateTimeOffset.UtcNow, SizeOf(targetPath), targetPath);
        await File
            .WriteAllTextAsync(Path.Combine(target, "manifest.json"), JsonSerializer.Serialize(info, ManifestOptions), cancellationToken)
            .ConfigureAwait(false);

        return info;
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
    /// Reads every manifest under a backup root, adding the ones that match the optional database filter.
    /// </summary>
    /// <param name="root">The backup root of one data directory.</param>
    /// <param name="databaseName">An optional database filter.</param>
    /// <param name="backups">The list to add to.</param>
    private static void ReadManifests(string root, string? databaseName, List<DatabaseBackupInfo> backups)
    {
        foreach (var manifestPath in Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories)) // NOSONAR:S6549 - same configured path/manifest scan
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

    private static async Task CopyAsync(string source, string target, CancellationToken cancellationToken)
    {
        // NOSONAR:S2083,S6549 - `source` is the database path the server was configured with (DatabaseInstanceConfiguration.DatabasePath),
        // never SQL text or request input; `target` is a generated id under that path's parent. Same trust boundary as the
        // documented SingleFileStorageProvider exception (docs/quality/SONAR_AND_COVERAGE.md); scoped to these calls.
        if (Directory.Exists(source)) // NOSONAR:S2083,S6549 - configured database path, not untrusted input
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)) // NOSONAR:S2083,S6549 - as above
            {
                cancellationToken.ThrowIfCancellationRequested();

                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true); // NOSONAR:S2083 - generated id under the configured path
            }

            return;
        }

        if (!File.Exists(source)) // NOSONAR:S2083,S6549 - configured database path, not untrusted input
        {
            throw new FileNotFoundException($"The database path '{source}' does not exist.", source);
        }

        await Task.Run(() => File.Copy(source, target, overwrite: true), cancellationToken).ConfigureAwait(false); // NOSONAR:S2083 - as above
    }

    private static long SizeOf(string path)
    {
        if (File.Exists(path)) // NOSONAR:S2083,S6549 - the copy this measures, same configured path
        {
            return new FileInfo(path).Length; // NOSONAR:S2083,S6549 - as above
        }

        if (!Directory.Exists(path)) // NOSONAR:S2083,S6549 - as above
        {
            return 0;
        }

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) // NOSONAR:S6549 - same configured path/manifest scan
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }
}
