// <copyright file="ScdbMigrator.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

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
    /// The explanation returned when the migration is attempted <b>without</b> the master passwords, which a logical copy
    /// needs (and which the old block-copy API never took), so a caller is told what to do instead of being handed a file
    /// that opens with no tables.
    /// </summary>
    internal const string NotSupportedMessage =
        "A migration needs the master passwords of the source and the target. Construct ScdbMigrator with both "
        + "(new ScdbMigrator(sourcePath, targetPath, sourcePassword, targetPassword)): the copy opens the source, replays its "
        + "schema as DDL and copies the rows with SQL. No file was touched.";

    private readonly DirectoryStorageProvider? _source;
    private readonly string _sourcePath;
    private readonly string _targetPath;
    private readonly string? _sourcePassword;
    private readonly string? _targetPassword;
    private readonly DatabaseOptions? _sourceOptions;
    private readonly DatabaseOptions? _targetOptions;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScdbMigrator"/> class. Without the master passwords the migration
    /// cannot be performed faithfully, so <see cref="MigrateAsync"/> reports that — construct the instance with both
    /// passwords to migrate.
    /// </summary>
    /// <param name="sourceDirectory">Path to the source database (either layout).</param>
    /// <param name="targetScdbPath">Path for the target database (either layout).</param>
    /// <param name="options">Database options for the target.</param>
    public ScdbMigrator(string sourceDirectory, string targetScdbPath, DatabaseOptions? options = null)
        : this(sourceDirectory, targetScdbPath, sourcePassword: null, targetPassword: null, sourceOptions: null, targetOptions: options)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ScdbMigrator"/> class for a real, <b>logical</b> migration: the
    /// source is opened with <paramref name="sourcePassword"/>, its schema is replayed as DDL and its rows are copied with
    /// SQL into the target, which is created with <paramref name="targetPassword"/>.
    /// </summary>
    /// <param name="sourcePath">Path to the source database — a directory or a <c>.scdb</c> file.</param>
    /// <param name="targetPath">Path for the target database — a directory or a <c>.scdb</c> file; must not exist yet.</param>
    /// <param name="sourcePassword">The source's master password.</param>
    /// <param name="targetPassword">The master password for the new database.</param>
    /// <param name="sourceOptions">Optional source options (for example a non-default page size).</param>
    /// <param name="targetOptions">Optional target options.</param>
    public ScdbMigrator(
        string sourcePath,
        string targetPath,
        string sourcePassword,
        string targetPassword,
        DatabaseOptions? sourceOptions = null,
        DatabaseOptions? targetOptions = null)
        : this(sourcePath, targetPath, sourcePassword, targetPassword, sourceOptions, targetOptions, validateSourceExists: true)
    {
    }

    private ScdbMigrator(
        string sourcePath,
        string targetPath,
        string? sourcePassword,
        string? targetPassword,
        DatabaseOptions? sourceOptions,
        DatabaseOptions? targetOptions,
        bool validateSourceExists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (validateSourceExists && !File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException($"Source database not found: {sourcePath}");
        }

        _sourcePath = sourcePath;
        _targetPath = targetPath;
        _sourcePassword = string.IsNullOrWhiteSpace(sourcePassword) ? null : sourcePassword;
        _targetPassword = string.IsNullOrWhiteSpace(targetPassword) ? null : targetPassword;
        _sourceOptions = sourceOptions;
        _targetOptions = targetOptions;

        // Block-level validation stays available for a directory source; a single-file source is validated by opening it.
        _source = validateSourceExists && Directory.Exists(sourcePath)
            ? DirectoryStorageProvider.Open(sourcePath, sourceOptions ?? new DatabaseOptions { StorageMode = StorageMode.SingleFile })
            : null;
    }

    /// <summary>
    /// Migrates the source database into the target.
    /// </summary>
    /// <param name="migrationOptions">Migration options; the progress reporter receives the copy's messages.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result. A failure carries the reason; the source is never modified.</returns>
    public async Task<MigrationResult> MigrateAsync(
        MigrationOptions? migrationOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (_sourcePassword is null || _targetPassword is null)
        {
            migrationOptions?.Progress?.Report(new MigrationProgress(
                "Migration refused: the master passwords are required for a logical copy", 0, 0));

            return new MigrationResult
            {
                Success = false,
                ErrorMessage = NotSupportedMessage,
            };
        }

        if (File.Exists(_targetPath) || Directory.Exists(_targetPath))
        {
            return new MigrationResult
            {
                Success = false,
                ErrorMessage = $"The target '{_targetPath}' already exists. A logical copy fills a fresh database, so an existing one is never overwritten.",
            };
        }

        var progress = migrationOptions?.Progress;
        var started = Stopwatch.StartNew();
        var factory = CreateFactory();

        IDatabase? source = null;
        IDatabase? target = null;
        try
        {
            progress?.Report(new MigrationProgress("Opening the source database...", 0, 0));
            source = OpenDatabase(factory, _sourcePath, _sourcePassword, _sourceOptions, readOnly: true);

            progress?.Report(new MigrationProgress("Creating the target database...", 0, 0));
            target = OpenDatabase(factory, _targetPath, _targetPassword, _targetOptions, encrypt: true);

            var statistics = LogicalDatabaseCopy.Copy(
                source,
                target,
                progress is null
                    ? null
                    : new Progress<string>(message => progress.Report(new MigrationProgress(message, 0, 0))));

            // Close both handles before reporting success, so the target is fully written to disk.
            DisposeDatabase(target);
            target = null;
            DisposeDatabase(source);
            source = null;

            started.Stop();
            progress?.Report(new MigrationProgress("Migration complete.", 0, 0));

            return new MigrationResult
            {
                Success = true,
                TablesCopied = statistics.Tables,
                RowsCopied = statistics.Rows,
                Duration = started.Elapsed,
            };
        }
        catch (Exception exception)
        {
            DisposeDatabase(target);
            DisposeDatabase(source);
            target = null;
            source = null;

            // The target did not exist before this call, so removing it cannot destroy anyone's data — and a half-written
            // database is worse than none.
            DeleteIfCreated(_targetPath);

            return new MigrationResult
            {
                Success = false,
                ErrorMessage = $"Migration failed: {exception.Message}",
                Duration = started.Elapsed,
            };
        }
        finally
        {
            DisposeDatabase(target);
            DisposeDatabase(source);
        }
    }

    /// <summary>Builds the DI container the two <see cref="Database"/> handles need.</summary>
    private static DatabaseFactory CreateFactory()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        return services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    /// <summary>Opens a database in either layout with its master password.</summary>
    /// <param name="factory">The factory to create the handle with.</param>
    /// <param name="path">The database path.</param>
    /// <param name="password">Its master password.</param>
    /// <param name="options">Optional options; omitted means the layout's defaults.</param>
    /// <param name="encrypt">
    /// Whether a <b>new</b> single-file database must be encrypted. Set for the target: an explicit target password means
    /// an encrypted target, and a migration must not silently hand back less protection than the source had (directory
    /// storage is always encrypted). For a source it stays <see langword="false"/> — an existing encrypted file is
    /// detected from its header.
    /// </param>
    private static IDatabase OpenDatabase(
        DatabaseFactory factory,
        string path,
        string password,
        DatabaseOptions? options,
        bool encrypt = false,
        bool readOnly = false)
    {
        if (options is not null)
        {
            options.EncryptionPassword = password;
            if (encrypt)
            {
                options.EnableEncryption = true;
            }

            // The source is only read by the logical copy. Opening it read-only lets a migration run while the
            // caller's own provider still holds the database (StorageFormatSwitcher) without competing writers.
            options.IsReadOnly = readOnly;
            return factory.CreateWithOptions(path, password, options);
        }

        if (encrypt && path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            var singleFileOptions = DatabaseOptions.CreateSingleFileDefault(enableEncryption: true);
            singleFileOptions.EncryptionPassword = password;
            return factory.CreateWithOptions(path, password, singleFileOptions);
        }

        return factory.Create(path, password, isReadOnly: readOnly);
    }

    private static void DisposeDatabase(IDatabase? database) => (database as IDisposable)?.Dispose();

    private static void DeleteIfCreated(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort: the failure that caused the cleanup is the one the caller needs to see.
        }
    }

    /// <summary>
    /// Validates the source database by reading its block metadata.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validation result with the block and byte totals it could read.</returns>
    public async Task<ValidationResult> ValidateSourceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_source is null)
        {
            return new ValidationResult
            {
                IsValid = false,
                ErrorMessage = "Block-level validation is only available for a directory source; a single-file source is validated by opening it.",
            };
        }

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

        _source?.Dispose();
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

    /// <summary>Gets or sets the number of tables created in the target (logical copy).</summary>
    public int TablesCopied { get; init; }

    /// <summary>Gets or sets the number of rows inserted into the target (logical copy).</summary>
    public long RowsCopied { get; init; }

    /// <summary>Gets or sets the error message if migration failed.</summary>
    public string? ErrorMessage { get; init; }

    /// <inheritdoc/>
    public override string ToString()
    {
        if (Success)
        {
            return $"Migration successful: {TablesCopied} table(s), {RowsCopied:N0} row(s) in {Duration.TotalSeconds:F2}s";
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

