// <copyright file="DatabaseMigrator.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Migration;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;

/// <summary>
/// Bidirectional conversion between the two storage layouts, as a <b>logical</b> copy: the source is opened with its
/// master password, its schema is replayed as DDL and its rows are copied with SQL through the engine's own write path.
/// <para>
/// This class used to stream the source's <c>*.dat</c> files into the target as blocks and report
/// <c>Success = true</c>, which produced a <c>.scdb</c> that opened with <b>no tables at all</b> — the layouts are not
/// block-compatible (directory storage keeps its schema in <c>meta.dat</c> and derives its record key from the password;
/// a <c>.scdb</c> file keeps its schema in <c>sys:tabledir</c> with its own key material). It is now a thin façade over
/// <see cref="ScdbMigrator"/>, which performs the logical copy, so the documented methods and the supported behaviour say
/// the same thing.
/// </para>
/// <para>
/// The single <c>password</c> parameter of each method is used for <b>both</b> sides: the source is read with it and the
/// target is created with it. Use <see cref="ScdbMigrator"/> directly to give the two databases different passwords.
/// </para>
/// </summary>
public static class DatabaseMigrator
{
    /// <summary>Migrates a directory-based database to single-file (<c>.scdb</c>) format.</summary>
    /// <param name="sourceDirectoryPath">Source database directory.</param>
    /// <param name="targetScdbPath">Target <c>.scdb</c> path; must not exist yet (a <c>.scdb</c> extension is added if missing).</param>
    /// <param name="password">Master password, used to read the source <b>and</b> to encrypt the target.</param>
    /// <param name="options">Optional target options (for example a non-default page size).</param>
    /// <param name="progress">Progress sink. The logical copy is one transaction, so it reports 0 at the start and 1 on
    /// completion rather than inventing intermediate values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result; a failure carries the reason and leaves no target behind.</returns>
    public static async Task<MigrationResult> MigrateToSingleFileAsync(
        string sourceDirectoryPath,
        string targetScdbPath,
        string password,
        DatabaseOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetScdbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        if (!Directory.Exists(sourceDirectoryPath))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDirectoryPath}");
        }

        if (!targetScdbPath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            targetScdbPath += ".scdb";
        }

        return await MigrateAsync(
            sourceDirectoryPath,
            targetScdbPath,
            password,
            StorageMode.Directory,
            StorageMode.SingleFile,
            options,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Migrates a single-file (<c>.scdb</c>) database to directory format.</summary>
    /// <param name="sourceScdbPath">Source <c>.scdb</c> file.</param>
    /// <param name="targetDirectoryPath">Target database directory; must not exist yet.</param>
    /// <param name="password">Master password, used to read the source <b>and</b> to encrypt the target.</param>
    /// <param name="options">Optional target options.</param>
    /// <param name="progress">Progress sink; 0 at the start and 1 on completion.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result; a failure carries the reason and leaves no target behind.</returns>
    public static async Task<MigrationResult> MigrateToDirectoryAsync(
        string sourceScdbPath,
        string targetDirectoryPath,
        string password,
        DatabaseOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceScdbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        if (!File.Exists(sourceScdbPath))
        {
            throw new FileNotFoundException($"Source .scdb file not found: {sourceScdbPath}", sourceScdbPath);
        }

        return await MigrateAsync(
            sourceScdbPath,
            targetDirectoryPath,
            password,
            StorageMode.SingleFile,
            StorageMode.Directory,
            options,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs the logical copy in either direction and maps the copy's statistics onto <see cref="MigrationResult"/>.
    /// </summary>
    private static async Task<MigrationResult> MigrateAsync(
        string sourcePath,
        string targetPath,
        string password,
        StorageMode sourceFormat,
        StorageMode targetFormat,
        DatabaseOptions? targetOptions,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new MigrationResult
        {
            SourcePath = sourcePath,
            TargetPath = targetPath,
            SourceFormat = sourceFormat,
            TargetFormat = targetFormat,
            StartTime = DateTime.UtcNow,
        };

        progress?.Report(0.0);

        try
        {
            using var migrator = new ScdbMigrator(
                sourcePath,
                targetPath,
                password,
                password,
                sourceOptions: null,
                targetOptions: targetOptions);

            var copy = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false }, cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();
            result.Success = copy.Success;
            result.ErrorMessage = copy.ErrorMessage;
            result.Duration = stopwatch.Elapsed;
            result.EndTime = DateTime.UtcNow;

            // "Files" are tables in a logical copy: there is no block stream to count, and reporting a block count the
            // copy never touched would be the same kind of fiction this class was rewritten to remove.
            result.TotalFiles = copy.TablesCopied;
            result.FilesMigrated = copy.Success ? copy.TablesCopied : 0;
            result.BytesMigrated = copy.Success ? SizeOf(targetPath) : 0;

            progress?.Report(copy.Success ? 1.0 : 0.0);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            result.Success = false;
            result.ErrorMessage = $"Migration failed: {exception.Message}";
            result.Duration = stopwatch.Elapsed;
            result.EndTime = DateTime.UtcNow;
            return result;
        }
    }

    /// <summary>
    /// Compares two databases logically: the same tables, the same number of rows in each, and the same views.
    /// </summary>
    /// <param name="path1">First database (either layout).</param>
    /// <param name="path2">Second database (either layout).</param>
    /// <param name="password">Master password — both databases must use it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The comparison result. It replaces a block-by-block comparison, which cannot work between the two layouts (their
    /// internal blocks have nothing in common) and therefore reported "valid" for a target that held no tables.
    /// </returns>
    public static Task<ValidationResult> ValidateMigrationAsync(
        string path1,
        string path2,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path1);
        ArgumentException.ThrowIfNullOrWhiteSpace(path2);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        cancellationToken.ThrowIfCancellationRequested();

        var result = new ValidationResult();
        var factory = CreateFactory();

        var first = factory.Create(path1, password);
        try
        {
            return ValidateAgainstOpenAsync(first, path1, path2, password, result, cancellationToken);
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Compares a database the caller already holds open against another database path, so validation works while
    /// the source handle is open under the single-writer rule.
    /// </summary>
    /// <param name="first">Already-open source database.</param>
    /// <param name="firstPath">Path backing <paramref name="first"/>.</param>
    /// <param name="secondPath">Database path to compare against.</param>
    /// <param name="password">Master password of the second database.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The comparison result.</returns>
    public static Task<ValidationResult> ValidateAgainstOpenAsync(
        IDatabase first,
        string firstPath,
        string secondPath,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentException.ThrowIfNullOrWhiteSpace(firstPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        cancellationToken.ThrowIfCancellationRequested();

        return ValidateAgainstOpenAsync(first, firstPath, secondPath, password, new ValidationResult(), cancellationToken);
    }

    private static Task<ValidationResult> ValidateAgainstOpenAsync(
        IDatabase first,
        string firstPath,
        string secondPath,
        string password,
        ValidationResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var factory = CreateFactory();
        var second = factory.Create(secondPath, password);
        try
        {
            Compare(first, second, firstPath, secondPath, result);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }

        result.IsValid = result.Differences.Count == 0;
        return Task.FromResult(result);
    }

    /// <summary>Fills <paramref name="result"/> with the logical differences between two open databases.</summary>
    private static void Compare(IDatabase first, IDatabase second, string path1, string path2, ValidationResult result)
    {
        var firstTables = ((IMetadataProvider)first).GetTables().Select(table => table.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
        var secondTables = ((IMetadataProvider)second).GetTables().Select(table => table.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();

        foreach (var table in firstTables.Except(secondTables, StringComparer.Ordinal))
        {
            result.Differences.Add($"Table '{table}' is missing from {path2}.");
        }

        foreach (var table in secondTables.Except(firstTables, StringComparer.Ordinal))
        {
            result.Differences.Add($"Table '{table}' is not in {path1}.");
        }

        foreach (var table in firstTables.Intersect(secondTables, StringComparer.Ordinal))
        {
            result.BlocksValidated++;
            var firstCount = first.ExecuteQuery($"SELECT * FROM {table}").Count;
            var secondCount = second.ExecuteQuery($"SELECT * FROM {table}").Count;
            if (firstCount != secondCount)
            {
                result.Differences.Add($"Table '{table}' holds {firstCount} row(s) in {path1} and {secondCount} in {path2}.");
            }
        }

        var firstViews = ((IMetadataProvider)first).GetViews().Select(view => view.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
        var secondViews = ((IMetadataProvider)second).GetViews().Select(view => view.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();

        foreach (var view in firstViews.Except(secondViews, StringComparer.Ordinal))
        {
            result.Differences.Add($"View '{view}' is missing from {path2}.");
        }

        foreach (var view in secondViews.Except(firstViews, StringComparer.Ordinal))
        {
            result.Differences.Add($"View '{view}' is not in {path1}.");
        }
    }

    /// <summary>
    /// Estimates the size of the converted database, from the source's own size on disk (plus 10 % for a directory source,
    /// whose per-table files become one page-aligned file).
    /// </summary>
    /// <param name="sourcePath">Source database path (either layout).</param>
    /// <param name="password">Master password. Unused — the size is read from the filesystem, not from the ciphertext.</param>
    /// <returns>Estimated size in bytes.</returns>
    public static long EstimateMigratedSize(string sourcePath, string password)
    {
        var mode = DetectStorageMode(sourcePath);

        if (mode == StorageMode.Directory)
        {
            var totalSize = Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
            return (long)(totalSize * 1.1);
        }

        return new FileInfo(sourcePath).Length;
    }

    /// <summary>Classifies a path as a directory database or a single-file one.</summary>
    private static StorageMode DetectStorageMode(string path)
    {
        if (File.Exists(path) && path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            return StorageMode.SingleFile;
        }

        if (Directory.Exists(path))
        {
            return StorageMode.Directory;
        }

        throw new ArgumentException($"Invalid database path: {path}", nameof(path));
    }

    /// <summary>The DI container the two database handles of a validation need.</summary>
    private static DatabaseFactory CreateFactory()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        return services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    /// <summary>Total size on disk of a database path, whichever layout it is.</summary>
    private static long SizeOf(string path)
    {
        if (Directory.Exists(path))
        {
            return Directory.GetFiles(path, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        }

        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }
}


/// <summary>
/// Result of a migration operation.
/// </summary>
public sealed class MigrationResult
{
    /// <summary>Gets or sets the source database path.</summary>
    public required string SourcePath { get; init; }

    /// <summary>Gets or sets the target database path.</summary>
    public required string TargetPath { get; init; }

    /// <summary>Gets or sets the source storage layout.</summary>
    public StorageMode SourceFormat { get; init; }

    /// <summary>Gets or sets the target storage layout.</summary>
    public StorageMode TargetFormat { get; init; }

    /// <summary>Gets or sets whether the migration succeeded.</summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets how many tables the source holds. A logical copy moves tables, not blocks, so this counts tables.
    /// </summary>
    public int TotalFiles { get; set; }

    /// <summary>Gets or sets how many tables were copied into the target.</summary>
    public int FilesMigrated { get; set; }

    /// <summary>
    /// Gets or sets how many tables were skipped. Always 0 for a logical copy into a fresh target: it copies everything.
    /// </summary>
    public int FilesSkipped { get; set; }

    /// <summary>Gets or sets the size of the written target on disk, in bytes.</summary>
    public long BytesMigrated { get; set; }

    /// <summary>Gets or sets the migration start time.</summary>
    public DateTime StartTime { get; set; }

    /// <summary>Gets or sets the migration end time.</summary>
    public DateTime EndTime { get; set; }

    /// <summary>Gets or sets the total migration duration.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Gets or sets the VACUUM duration. Always <see langword="null"/>: a logical copy writes fresh pages.</summary>
    public TimeSpan? VacuumDuration { get; set; }

    /// <summary>Gets or sets the error message (if failed).</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Gets the migration throughput in MB/s.</summary>
    public double ThroughputMBps => Duration.TotalSeconds > 0
        ? (BytesMigrated / 1024.0 / 1024.0) / Duration.TotalSeconds
        : 0;
}

/// <summary>
/// Result of a validation operation.
/// </summary>
public sealed class ValidationResult
{
    /// <summary>Gets or sets whether the two databases hold the same tables, rows and views.</summary>
    public bool IsValid { get; set; }

    /// <summary>Gets or sets how many tables were compared (row counts in both databases).</summary>
    public int BlocksValidated { get; set; }

    /// <summary>Gets the list of differences found.</summary>
    public List<string> Differences { get; } = new();
}

/// <summary>
/// Checkpoint for an incremental (block-level) migration.
/// <para>
/// Not written by <see cref="DatabaseMigrator"/> any more: a logical copy is one transaction into a fresh target, so there
/// is nothing to resume. The type is retained because it is registered in the AOT JSON context.
/// </para>
/// </summary>
internal sealed class MigrationCheckpoint
{
    /// <summary>Gets the set of migrated block names.</summary>
    public HashSet<string> MigratedBlocks { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the last update timestamp.</summary>
    public DateTime LastUpdate { get; set; } = DateTime.UtcNow;
}

