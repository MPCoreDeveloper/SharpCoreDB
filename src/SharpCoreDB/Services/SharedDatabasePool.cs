// <copyright file="SharedDatabasePool.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Services;

/// <summary>
/// The process-wide pool of database engines: one engine per database file, shared by every connection of this
/// process (issue #918). The ADO.NET provider (<c>SharpCoreDB.Data.Provider</c>) and the EF Core provider
/// (<c>SharpCoreDB.EntityFrameworkCore</c>) both take their <see cref="IDatabase"/> from here, so a file has one
/// engine — its statement lock, its caches, its WAL — however many connections or <c>DbContext</c> instances are
/// open on it. Before this type existed each EF Core connection created its own engine
/// (<c>DatabaseFactory.Create</c>), so two live contexts were two engines writing one file: lost rows and
/// <c>ScdbCorruptionException</c>.
/// <para>
/// Two connections that name the same database, mode and password share one instance and count up; a second
/// read-write connection with a different password is refused rather than given a second writer; a read-only
/// connection is not pooled at all (<see cref="CreateUnpooled"/>), because a pooled reader would answer from the
/// state it opened instead of the data as it is now.
/// </para>
/// </summary>
internal sealed class SharedDatabasePool
{
    private static readonly Lazy<SharedDatabasePool> _instance = new(() => new SharedDatabasePool());

    // Ordinal, not OrdinalIgnoreCase: the key carries the password, and a password is case-sensitive. The path part is
    // lower-cased on Windows inside GenerateCacheKey, where the file system ignores case.
    private readonly ConcurrentDictionary<string, PooledInstance> _pool = new(StringComparer.Ordinal);

    private readonly Lock _lockObject = new();

    /// <summary>
    /// How two database paths are compared in this process: the file systems of Windows and macOS ignore case, the
    /// Linux ones do not.
    /// </summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>Gets the singleton instance of the pool.</summary>
    public static SharedDatabasePool Instance => _instance.Value;

    /// <summary>Represents a pooled database instance with reference counting.</summary>
    private sealed class PooledInstance
    {
        public required IDatabase Database { get; init; }

        public required string ConnectionString { get; init; }

        public required string Password { get; init; }

        /// <summary>Gets whether this instance was opened read-only; a reader and a writer are two instances.</summary>
        public required bool ReadOnly { get; init; }

        /// <summary>Gets the full, normalised path this instance was opened for.</summary>
        public required string NormalizedPath { get; init; }

        public int ReferenceCount { get; set; } = 1;

        public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Acquires a database instance from the pool.
    /// If an instance exists for the given database path and password, it is reused
    /// and the reference count is incremented. Otherwise, a new instance is created.
    /// </summary>
    /// <param name="dbPath">Path to the database file or directory.</param>
    /// <param name="password">Database password, exactly as supplied.</param>
    /// <param name="connectionString">The full connection string (kept for diagnostics).</param>
    /// <param name="readOnly">Whether the database should be opened in read-only mode.</param>
    /// <param name="config">Optional dialect/rowid configuration selected by the connection string.</param>
    /// <returns>A database instance that must be released via <see cref="ReleaseInstance"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// The path is already open with a password that differs from this one.
    /// </exception>
    public IDatabase AcquireInstance(
        string dbPath,
        string password,
        string connectionString,
        bool readOnly = false,
        DatabaseConfig? config = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Keyed by the database path, the open mode and the password, never by a hash of the connection string: a 32-bit
        // hash let two different databases share an instance and let a password that differed only in case in
        // (GHSA-64x6-xm68-562m). The mode is part of the key so a read-only reader and a read-write writer of the same
        // database are two instances that can live side by side in one process.
        var cacheKey = GenerateCacheKey(dbPath, password, readOnly, config);
        var normalizedPath = Path.GetFullPath(dbPath);

        lock (_lockObject)
        {
            if (_pool.TryGetValue(cacheKey, out var pooled))
            {
                // Defence in depth: a hit must describe this database, this mode and this password. The comparison is
                // constant-time so a wrong password cannot be probed character by character through timing.
                if (!PasswordsMatch(pooled.Password, password) ||
                    pooled.ReadOnly != readOnly ||
                    !string.Equals(pooled.NormalizedPath, normalizedPath, PathComparison))
                {
                    throw new InvalidOperationException(
                        $"The database '{dbPath}' is already open in this process with different credentials or mode. " +
                        "Close that connection first, or supply the same password and ReadOnly setting.");
                }

                pooled.ReferenceCount++;
                return pooled.Database;
            }

            // A second read-write connection with a different password would open a second writer on the same file: two
            // caches that cannot see each other, two WAL writers, one database. That is not a freshness question but a
            // corruption one, so it is refused rather than pooled. (A read-write connection with the *same* password took
            // the hit above and shares the instance, which is why two writers in one process do see each other's data.)
            if (!readOnly)
            {
                if (_pool.Values.Any(existing =>
                        !existing.ReadOnly &&
                        string.Equals(existing.NormalizedPath, normalizedPath, PathComparison)))
                {
                    throw new InvalidOperationException(
                        $"The database '{dbPath}' is already open read-write in this process with a different " +
                        "password. A database has one writer per process: close that connection first, or use the " +
                        "same password.");
                }
            }

            // Create new instance
            var services = new ServiceCollection();
            services.AddSharpCoreDB();
            var serviceProvider = services.BuildServiceProvider();

            try
            {
                var factory = serviceProvider.GetRequiredService<DatabaseFactory>();
                var database = factory.Create(dbPath, password, isReadOnly: readOnly, config: config);

                var instance = new PooledInstance
                {
                    Database = database,
                    ConnectionString = connectionString,
                    Password = password,
                    ReadOnly = readOnly,
                    NormalizedPath = normalizedPath,
                };

                _pool.TryAdd(cacheKey, instance);
                return database;
            }
            catch
            {
                if (serviceProvider is IDisposable disposable)
                {
                    disposable.Dispose();
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Releases a reference to a database instance.
    /// When the reference count reaches zero, the instance is disposed and removed from the pool.
    /// </summary>
    /// <param name="dbPath">Path to the database file or directory (for cache key lookup).</param>
    /// <param name="password">The database password, exactly as supplied when it was acquired.</param>
    /// <param name="readOnly">The mode it was acquired in; a reader and a writer are separate instances.</param>
    /// <param name="config">The same dialect/rowid configuration passed to <see cref="AcquireInstance"/>.</param>
    public void ReleaseInstance(string dbPath, string password, bool readOnly = false, DatabaseConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        var cacheKey = GenerateCacheKey(dbPath, password, readOnly, config);

        lock (_lockObject)
        {
            if (_pool.TryGetValue(cacheKey, out var pooled))
            {
                pooled.ReferenceCount--;

                if (pooled.ReferenceCount <= 0)
                {
                    _pool.TryRemove(cacheKey, out _);

                    try
                    {
                        // Attempt to force save and close
                        pooled.Database.ForceSave();
                    }
                    catch
                    {
                        // Suppress errors during cleanup
                    }

                    if (pooled.Database is IDisposable disposable)
                    {
                        try
                        {
                            disposable.Dispose();
                        }
                        catch
                        {
                            // Suppress disposal errors
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Clears all instances from the pool and disposes them.
    /// Should be called during application shutdown.
    /// </summary>
    public void Clear()
    {
        lock (_lockObject)
        {
            foreach (var kvp in _pool)
            {
                try
                {
                    kvp.Value.Database.ForceSave();
                }
                catch
                {
                    // Suppress errors
                }

                if (kvp.Value.Database is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch
                    {
                        // Suppress errors
                    }
                }
            }

            _pool.Clear();
        }
    }

    /// <summary>
    /// Creates a database instance that is not kept in the pool, for a read-only connection.
    /// </summary>
    /// <remarks>
    /// A pooled instance answers from the state it opened, so a reader that borrowed one would keep showing an older
    /// snapshot after another instance wrote. A read-only instance is cheap (no storage engine, no WAL, no flush), so one
    /// per open is the honest trade: <c>Open</c> reads the current data, <c>Close</c> disposes it.
    /// </remarks>
    /// <param name="dbPath">Path to the database file or directory.</param>
    /// <param name="password">Database password, exactly as supplied.</param>
    /// <param name="readOnly">Whether the instance is opened read-only (this helper exists for the read-only case).</param>
    /// <param name="config">Optional dialect/rowid configuration selected by the connection string.</param>
    /// <returns>The instance and the service provider that owns it, both of which the caller disposes.</returns>
    internal static (IDatabase Database, IDisposable Services) CreateUnpooled(
        string dbPath,
        string password,
        bool readOnly,
        DatabaseConfig? config = null)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var provider = services.BuildServiceProvider();

        try
        {
            var factory = provider.GetRequiredService<DatabaseFactory>();
            return (factory.Create(dbPath, password, readOnly, config), provider);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the pool key. It is the full database path, the open mode and the password, all verbatim, so it cannot
    /// collide with another database, a password that differs only in case is a different key (GHSA-64x6-xm68-562m),
    /// and a reader and a writer of one database are two entries. The path is lower-cased on Windows alone, because that
    /// is where the file system ignores case; the password never is.
    /// </summary>
    /// <param name="dbPath">Path to the database file or directory.</param>
    /// <param name="password">Database password, exactly as supplied.</param>
    /// <param name="readOnly">Whether the instance is opened read-only.</param>
    /// <param name="config">Optional dialect/rowid configuration; non-default values form a separate pool entry.</param>
    /// <returns>The pool key.</returns>
    private static string GenerateCacheKey(string dbPath, string password, bool readOnly, DatabaseConfig? config = null)
    {
        var fullPath = Path.GetFullPath(dbPath);
        if (OperatingSystem.IsWindows())
        {
            fullPath = fullPath.ToLowerInvariant();
        }

        // '\n' cannot occur in a path on any supported platform, so no path/password pair can be spelled like another.
        var key = fullPath + "\n" + (readOnly ? "read-only" : "read-write") + "\n" + password;
        if (config is not null &&
            (config.SqlDialect != SqlDialectKind.Native
                || config.SqliteRowIdMode != SqliteRowIdMode.NativeUlid
                || config.ConcurrencyMode != ConcurrencyMode.SingleWriter))
        {
            key += "\n" + config.SqlDialect + "\n" + config.SqliteRowIdMode + "\n" + config.ConcurrencyMode;
        }

        return key;
    }

    /// <summary>
    /// Compares two passwords without leaking where the first difference is.
    /// </summary>
    /// <param name="left">First password.</param>
    /// <param name="right">Second password.</param>
    /// <returns><see langword="true"/> when they are the same sequence of characters.</returns>
    private static bool PasswordsMatch(string left, string right)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left),
            Encoding.UTF8.GetBytes(right));
}
