// <copyright file="StorageFormatSwitcher.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Enables runtime switching between storage formats.
/// <para>
/// Only same-format use is available: opening a provider of either layout works, but <b>converting</b> a database between
/// the directory (multi-file) and single-file (<c>.scdb</c>) formats is refused by
/// <see cref="SwitchToScdbAsync"/>/<see cref="SwitchToDirectoryAsync"/>, because the layouts are not block-compatible
/// (see <see cref="ScdbMigrator"/>). A faithful conversion is a logical copy — schema through the metadata contract, rows
/// through SQL — and needs the source's master password.
/// </para>
/// </summary>
/// <remarks>
/// ✅ SCDB Phase 4: cross-format compatibility layer.
///
/// Use cases:
/// - Development: Directory format for debugging, SCDB for production (chosen at open time)
/// - Testing: Compare behaviour between formats
/// </remarks>
public sealed class StorageFormatSwitcher : IDisposable
{
    private IStorageProvider _currentProvider;
    private readonly Lock _switchLock = new();
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageFormatSwitcher"/> class.
    /// </summary>
    /// <param name="initialProvider">The initial storage provider.</param>
    public StorageFormatSwitcher(IStorageProvider initialProvider)
    {
        ArgumentNullException.ThrowIfNull(initialProvider);
        _currentProvider = initialProvider;
    }

    /// <summary>
    /// Gets the current storage provider.
    /// </summary>
    public IStorageProvider CurrentProvider
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _currentProvider;
        }
    }

    /// <summary>
    /// Gets the current storage mode.
    /// </summary>
    public StorageMode CurrentMode => _currentProvider.Mode;

    /// <summary>
    /// Converts this database to the single-file (<c>.scdb</c>) format, given both master passwords.
    /// <para>
    /// The password-less overload below refuses, and that stays true: this switcher holds an <b>already-open</b> provider and
    /// has no password with which to open a second database. With the passwords it can do the honest thing — run
    /// <see cref="ScdbMigrator"/>, a logical copy through the engine's own DDL and SQL — and, on success, replace
    /// <see cref="CurrentProvider"/> with the new file's provider and dispose the old one, which is what "switching" means
    /// for the caller.
    /// </para>
    /// </summary>
    /// <param name="scdbPath">Target <c>.scdb</c> path; must not exist yet.</param>
    /// <param name="sourcePassword">The current database's master password.</param>
    /// <param name="targetPassword">The master password for the new file.</param>
    /// <param name="options">Options for the new provider.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result; on failure the current provider and database are left untouched.</returns>
    public async Task<MigrationResult> SwitchToScdbAsync(
        string scdbPath,
        string sourcePassword,
        string targetPassword,
        DatabaseOptions? options = null,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(scdbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPassword);

        lock (_switchLock)
        {
            if (_currentProvider.Mode == StorageMode.SingleFile)
            {
                return new MigrationResult
                {
                    Success = true,
                    ErrorMessage = "Already using SingleFile format",
                };
            }
        }

        using var migrator = new ScdbMigrator(
            _currentProvider.RootPath,
            scdbPath,
            sourcePassword,
            targetPassword,
            sourceOptions: null,
            targetOptions: options);

        var result = await migrator.MigrateAsync(
            new MigrationOptions
            {
                CreateBackup = true,
                ValidateAfterMigration = true,
                Progress = progress,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Success)
        {
            lock (_switchLock)
            {
                var oldProvider = _currentProvider;

                // The file was created with `targetPassword`, so it is encrypted: the provider that replaces the old one
                // must open it with that password and with encryption on, or it would refuse its own conversion.
                var newOptions = options ?? new DatabaseOptions();
                newOptions.StorageMode = StorageMode.SingleFile;
                newOptions.EnableEncryption = true;
                newOptions.EncryptionPassword = targetPassword;

                _currentProvider = SingleFileStorageProvider.Open(scdbPath, newOptions);

                oldProvider.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// Reports that switching to the SCDB single-file format is not supported, and why. The current provider is left
    /// untouched, so the database keeps working exactly as it did.
    /// </summary>
    /// <param name="scdbPath">Path for the SCDB file.</param>
    /// <param name="options">Database options.</param>
    /// <param name="progress">Optional progress reporter, which carries the reason.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A failed <see cref="MigrationResult"/> carrying <see cref="ScdbMigrator.NotSupportedMessage"/>.</returns>
    public async Task<MigrationResult> SwitchToScdbAsync(
        string scdbPath,
        DatabaseOptions? options = null,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        
        lock (_switchLock)
        {
            if (_currentProvider.Mode == StorageMode.SingleFile)
            {
                return new MigrationResult
                {
                    Success = true,
                    ErrorMessage = "Already using SingleFile format",
                };
            }
        }
        
        // Migrate from Directory to SCDB
        using var migrator = new ScdbMigrator(
            _currentProvider.RootPath,
            scdbPath,
            options);
        
        var result = await migrator.MigrateAsync(
            new MigrationOptions
            {
                CreateBackup = true,
                ValidateAfterMigration = true,
                Progress = progress,
            },
            cancellationToken);
        
        if (result.Success)
        {
            lock (_switchLock)
            {
                var oldProvider = _currentProvider;
                
                // Open new SCDB provider
                _currentProvider = SingleFileStorageProvider.Open(scdbPath, options ?? new DatabaseOptions
                {
                    StorageMode = StorageMode.SingleFile
                });
                
                // Dispose old provider
                oldProvider.Dispose();
            }
        }
        
        return result;
    }

    /// <summary>
    /// Exports this database to the directory (multi-file) format, given both master passwords.
    /// <para>
    /// The password-less overload refuses for the reason it states; with the passwords this runs the same logical copy as
    /// <see cref="ScdbMigrator"/> in the other direction and, on success, points <see cref="CurrentProvider"/> at the new
    /// directory and disposes the old provider.
    /// </para>
    /// </summary>
    /// <param name="directoryPath">Target directory; must not exist yet.</param>
    /// <param name="sourcePassword">The current file's master password.</param>
    /// <param name="targetPassword">The master password for the new directory.</param>
    /// <param name="options">Options for the new provider.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The migration result; on failure the current provider and database are left untouched.</returns>
    public async Task<MigrationResult> SwitchToDirectoryAsync(
        string directoryPath,
        string sourcePassword,
        string targetPassword,
        DatabaseOptions? options = null,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPassword);

        lock (_switchLock)
        {
            if (_currentProvider.Mode == StorageMode.Directory)
            {
                return new MigrationResult
                {
                    Success = true,
                    ErrorMessage = "Already using Directory format",
                };
            }
        }

        using var migrator = new ScdbMigrator(
            _currentProvider.RootPath,
            directoryPath,
            sourcePassword,
            targetPassword,
            sourceOptions: null,
            targetOptions: options);

        var result = await migrator.MigrateAsync(
            new MigrationOptions
            {
                CreateBackup = true,
                ValidateAfterMigration = true,
                Progress = progress,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Success)
        {
            lock (_switchLock)
            {
                var oldProvider = _currentProvider;

                // The new directory database is keyed by `targetPassword`, so the provider that replaces the old one has to
                // know it — otherwise the very first read fails.
                var newOptions = options ?? new DatabaseOptions();
                newOptions.StorageMode = StorageMode.Directory;
                newOptions.EncryptionPassword = targetPassword;

                _currentProvider = DirectoryStorageProvider.Open(directoryPath, newOptions);
                oldProvider.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// Reports that exporting to the directory (multi-file) format is not supported, and why.
    /// </summary>
    /// <param name="directoryPath">Path for the directory.</param>
    /// <param name="options">Database options.</param>
    /// <param name="progress">Optional progress reporter, which carries the reason.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A failed export result carrying <see cref="ScdbMigrator.NotSupportedMessage"/>.</returns>
    public Task<MigrationResult> SwitchToDirectoryAsync(
        string directoryPath,
        DatabaseOptions? options = null,
        IProgress<MigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_switchLock)
        {
            if (_currentProvider.Mode == StorageMode.Directory)
            {
                return Task.FromResult(new MigrationResult
                {
                    Success = true,
                    ErrorMessage = "Already using Directory format",
                });
            }
        }

        // Refused for the same reason as the directory → .scdb direction (see ScdbMigrator): the layouts are not
        // block-compatible, so copying blocks produces a directory no directory-mode database can read. Reporting the
        // limitation beats exporting something that silently is not the database.
        progress?.Report(new MigrationProgress(
            "Export refused: the two storage layouts are not block-compatible", 0, 0));

        return Task.FromResult(new MigrationResult
        {
            Success = false,
            ErrorMessage = ScdbMigrator.NotSupportedMessage,
        });
    }
    /// <summary>
    /// Creates a new instance with the optimal format for the given use case.
    /// </summary>
    /// <param name="path">Database path.</param>
    /// <param name="useCase">The intended use case.</param>
    /// <param name="options">Database options.</param>
    /// <returns>Configured storage switcher.</returns>
    public static StorageFormatSwitcher CreateForUseCase(
        string path,
        StorageUseCase useCase,
        DatabaseOptions? options = null)
    {
        var opts = options ?? new DatabaseOptions();
        
        IStorageProvider provider = useCase switch
        {
            StorageUseCase.Development => DirectoryStorageProvider.Open(path, opts),
            StorageUseCase.Production => SingleFileStorageProvider.Open(path + ".scdb", new DatabaseOptions 
            { 
                StorageMode = StorageMode.SingleFile, 
                CreateImmediately = true,
                PageSize = opts.PageSize > 0 ? opts.PageSize : 4096,
            }),
            StorageUseCase.Testing => DirectoryStorageProvider.Open(path, opts),
            StorageUseCase.HighPerformance => SingleFileStorageProvider.Open(path + ".scdb", new DatabaseOptions 
            { 
                StorageMode = StorageMode.SingleFile, 
                CreateImmediately = true,
                PageSize = opts.PageSize > 0 ? opts.PageSize : 4096,
            }),
            _ => DirectoryStorageProvider.Open(path, opts)
        };
        
        return new StorageFormatSwitcher(provider);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        
        lock (_switchLock)
        {
            _currentProvider.Dispose();
            _disposed = true;
        }
    }
}

/// <summary>
/// Storage use cases for automatic format selection.
/// </summary>
public enum StorageUseCase
{
    /// <summary>Development/debugging - uses Directory format for easy inspection.</summary>
    Development,
    
    /// <summary>Production - uses SCDB format for optimal performance.</summary>
    Production,
    
    /// <summary>Testing - uses Directory format for isolation.</summary>
    Testing,
    
    /// <summary>High performance - uses SCDB with optimizations.</summary>
    HighPerformance,
}
