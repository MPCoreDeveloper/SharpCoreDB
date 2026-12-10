// <copyright file="ScdbMigrator.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Reports that a database cannot be migrated between the directory (multi-file) and single-file (<c>.scdb</c>) formats
/// by copying storage blocks.
/// <para>
/// The two layouts are not block-compatible, and the previous implementation — which streamed directory <c>*.dat</c>
/// files into the target as blocks and reported success — produced a <c>.scdb</c> file that opened with <b>no tables at
/// all</b>. Directory storage keeps its schema in <c>meta.dat</c> (read through <c>IStorage</c>, not as a block) and
/// encrypts every record with a key derived from the master password, while a <c>.scdb</c> file keeps its schema in
/// <c>sys:tabledir</c> with its own key material; the source's table files also do not round-trip through
/// <see cref="DirectoryStorageProvider.EnumerateBlocks"/> plus its block-name-to-path mapping (a nested
/// <c>tables/x.dat</c> enumerates as <c>tables:x</c> and resolves to <c>tables_x.dat</c>), and a target's table directory
/// is only written by the engine's own DDL.
/// </para>
/// <para>
/// A faithful migration therefore has to be <b>logical</b>: open the source database, replay its schema
/// (<c>IMetadataProvider.GetCreateTableScript</c> already round-trips keys, uniques, foreign keys, CHECK constraints and
/// defaults; <c>GetConstraints</c>/<c>GetViews</c> cover the catalogue) and copy the rows with SQL. That needs the
/// source's master password — which the block-copy API never took — so it is an owner decision rather than something
/// this type invents. Until it exists, this type reports the limitation instead of destroying the database quietly.
/// </para>
/// </summary>
public sealed class ScdbMigrator : IDisposable
{
    /// <summary>
    /// The explanation <see cref="MigrateAsync"/> and <see cref="StorageFormatSwitcher.SwitchToDirectoryAsync"/> return,
    /// so a caller is told what happened, why, and what to do instead.
    /// </summary>
    internal const string NotSupportedMessage =
        "Migrating between the directory (multi-file) and single-file (.scdb) formats is not supported: the layouts are not block-compatible, "
        + "so a block copy produces a file that opens with no tables. The database was left unchanged. Recreate it in the target format instead - "
        + "read the schema through IMetadataProvider (GetCreateTableScript, GetConstraints, GetViews) and copy the rows with SQL.";

    private readonly DirectoryStorageProvider _source;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScdbMigrator"/> class.
    /// </summary>
    /// <param name="sourceDirectory">Path to the source directory-based database.</param>
    /// <param name="targetScdbPath">Path for the target SCDB file.</param>
    /// <param name="options">Database options for the target.</param>
    public ScdbMigrator(string sourceDirectory, string targetScdbPath, DatabaseOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetScdbPath);

        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDirectory}");
        }

        _source = DirectoryStorageProvider.Open(
            sourceDirectory,
            options ?? new DatabaseOptions { StorageMode = StorageMode.SingleFile });
    }

    /// <summary>
    /// Reports that the requested migration is not supported, and why.
    /// </summary>
    /// <param name="migrationOptions">Migration options; only the progress reporter is used, to carry the reason.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A failed <see cref="MigrationResult"/> carrying <see cref="NotSupportedMessage"/>.</returns>
    public Task<MigrationResult> MigrateAsync(
        MigrationOptions? migrationOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        migrationOptions?.Progress?.Report(new MigrationProgress(
            "Migration refused: the two storage layouts are not block-compatible", 0, 0));

        return Task.FromResult(new MigrationResult
        {
            Success = false,
            ErrorMessage = NotSupportedMessage,
        });
    }

    /// <summary>
    /// Validates the source database by reading its block metadata.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validation result with the block and byte totals it could read.</returns>
    public async Task<ValidationResult> ValidateSourceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var totalBlocks = 0;
        var totalBytes = 0L;

        try
        {
            foreach (var blockName in _source.EnumerateBlocks())
            {
                cancellationToken.ThrowIfCancellationRequested();

                var metadata = _source.GetBlockMetadata(blockName);
                if (metadata != null)
                {
                    totalBlocks++;
                    totalBytes += metadata.Size;
                }
            }

            return new ValidationResult
            {
                IsValid = true,
                TotalBlocks = totalBlocks,
                TotalBytes = totalBytes,
            };
        }
        catch (Exception ex)
        {
            return new ValidationResult
            {
                IsValid = false,
                ErrorMessage = ex.Message,
            };
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;

        _source.Dispose();
        _disposed = true;
    }
}

/// <summary>
/// Options for database migration.
/// <para>
/// Kept for source compatibility: while <see cref="ScdbMigrator"/> refuses the migration (the two layouts are not
/// block-compatible), only <see cref="Progress"/> is used — to carry the refusal's reason.
/// </para>
/// </summary>
public sealed record MigrationOptions
{
    /// <summary>Gets or sets whether to create a backup before migration (inert; see the type remarks).</summary>
    public bool CreateBackup { get; init; } = true;

    /// <summary>Gets or sets whether to validate data after migration (inert; see the type remarks).</summary>
    public bool ValidateAfterMigration { get; init; } = true;

    /// <summary>Gets or sets whether to delete the source after successful migration (inert; see the type remarks).</summary>
    public bool DeleteSourceAfterSuccess { get; init; } = false;

    /// <summary>Gets or sets the batch size for progress reporting (inert; see the type remarks).</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>Gets or sets the progress reporter, which now carries the refusal's reason.</summary>
    public IProgress<MigrationProgress>? Progress { get; init; }
}

/// <summary>
/// Migration progress information.
/// </summary>
public sealed record MigrationProgress(string Message, int CurrentBlock, int TotalBlocks)
{
    /// <summary>
    /// Gets the completion percentage.
    /// </summary>
    public double PercentComplete => TotalBlocks > 0 ? (double)CurrentBlock / TotalBlocks * 100 : 0;
}

/// <summary>
/// Result of a migration operation.
/// </summary>
public sealed record MigrationResult
{
    /// <summary>Gets or sets whether the migration was successful.</summary>
    public bool Success { get; init; }

    /// <summary>Gets or sets the number of blocks migrated.</summary>
    public int BlocksMigrated { get; init; }

    /// <summary>Gets or sets the total bytes migrated.</summary>
    public long BytesMigrated { get; init; }

    /// <summary>Gets or sets the migration duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Gets or sets the compression ratio achieved.</summary>
    public double CompressionRatio { get; init; } = 1.0;

    /// <summary>Gets or sets the error message if migration failed.</summary>
    public string? ErrorMessage { get; init; }

    /// <inheritdoc/>
    public override string ToString()
    {
        if (Success)
        {
            return $"Migration successful: {BlocksMigrated} blocks, {BytesMigrated:N0} bytes in {Duration.TotalSeconds:F2}s";
        }

        return $"Migration failed: {ErrorMessage}";
    }
}

/// <summary>
/// Result of a validation operation.
/// </summary>
public sealed record ValidationResult
{
    /// <summary>Gets or sets whether the validation passed.</summary>
    public bool IsValid { get; init; }

    /// <summary>Gets or sets the total number of blocks.</summary>
    public int TotalBlocks { get; init; }

    /// <summary>Gets or sets the total bytes.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Gets or sets the error message if validation failed.</summary>
    public string? ErrorMessage { get; init; }
}

