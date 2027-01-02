// <copyright file="DatabaseFactory.Password.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;

/// <summary>
/// Changing the master password of an existing database, given the current one.
/// <para>
/// The two layouts need entirely different work, so the cost differs by orders of magnitude:
/// </para>
/// <list type="bullet">
/// <item>
/// <b>Single-file (<c>.scdb</c>)</b> — the file already uses envelope encryption: a random data-encryption-key is stored in
/// the header wrapped by a key derived from the password (<c>KdfSalt</c> + <c>WrappedDek</c> + <c>KdfIterations</c>, with an
/// <c>EncryptionKeyId</c> rotation counter). Changing the password re-wraps that same DEK under a fresh salt and bumps the
/// counter: <b>O(1)</b>, no data is rewritten.
/// </item>
/// <item>
/// <b>Directory (multi-file)</b> — there is no data-key indirection: every record is encrypted with a key derived from the
/// password, and the schema lives in <c>meta.dat</c> under the same key. A new password therefore means rewriting the
/// database, which is done as a logical copy into a sibling directory (schema as DDL, rows as SQL, catalogue replayed)
/// followed by an atomic swap — so nothing is lost, including CHECK constraints, indexes, views, procedures and the user
/// store.
/// </item>
/// </list>
/// </summary>
public partial class DatabaseFactory
{
    /// <summary>
    /// Changes the master password of an existing database.
    /// </summary>
    /// <param name="dbPath">Path to the database — a directory or a <c>.scdb</c> file.</param>
    /// <param name="currentPassword">The password the database is currently encrypted with.</param>
    /// <param name="newPassword">The password to encrypt it with from now on.</param>
    /// <param name="config">Optional database configuration (used to resolve the storage mode).</param>
    /// <param name="options">Optional options for opening the database.</param>
    /// <returns>
    /// The rotation result. <see cref="EncryptionRotationResult.Success"/> is <see langword="false"/> with a reason when the
    /// current password is wrong, the database is not encrypted, or the rewrite failed; the database is then left as it was.
    /// </returns>
    /// <remarks>
    /// For a directory database the result's <see cref="EncryptionRotationResult.BlocksReEncrypted"/> counts the tables that
    /// were rewritten, since that layout has no blocks to re-encrypt.
    /// </remarks>
    public EncryptionRotationResult ChangePassword(
        string dbPath,
        string currentPassword,
        string newPassword,
        DatabaseConfig? config = null,
        DatabaseOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPassword);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                "The current password and the new password are the same.");
        }

        var resolvedOptions = options ?? DetectStorageMode(dbPath, config);
        resolvedOptions.EncryptionPassword = currentPassword;

        if (IsSingleFilePath(dbPath) || resolvedOptions.StorageMode == StorageMode.SingleFile)
        {
            // Asking for encryption lets the FILE decide: an encrypted header unwraps with the password, and an
            // unencrypted one fails with "not created with password-based encryption" — which is the honest answer, since
            // there is no key material to re-wrap.
            resolvedOptions.EnableEncryption = true;
            return this.ChangeSingleFilePassword(dbPath, currentPassword, newPassword, resolvedOptions);
        }

        return this.ReEncryptDirectoryDatabase(dbPath, currentPassword, newPassword, resolvedOptions, config);
    }

    /// <summary>Single-file: open with the current password and re-wrap the data key (O(1)).</summary>
    private EncryptionRotationResult ChangeSingleFilePassword(
        string dbPath,
        string currentPassword,
        string newPassword,
        DatabaseOptions options)
    {
        IDatabase database;
        try
        {
            database = this.CreateWithOptions(dbPath, currentPassword, options);
        }
        catch (Exception exception) when (exception is InvalidOperationException or CryptographicException)
        {
            var hint = exception.Message.Contains("not created with password-based encryption", StringComparison.OrdinalIgnoreCase)
                ? " This file is not encrypted, so there is nothing to re-key: create it with "
                  + "DatabaseOptions.CreateSingleFileDefault(enableEncryption: true) and an EncryptionPassword."
                : string.Empty;

            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                $"The database could not be opened with the current password: {exception.Message}{hint}");
        }

        try
        {
            return database.ChangeEncryptionPasswordAsync(newPassword).GetAwaiter().GetResult();
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Mirrors <c>DetectStorageMode</c>: a path ending in <c>.scdb</c>, or an existing file, is a single-file database.
    /// </summary>
    private static bool IsSingleFilePath(string dbPath) =>
        dbPath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase) ||
        (File.Exists(dbPath) && !Directory.Exists(dbPath));

    /// <summary>
    /// Directory layout: rewrite the database under the new key. There is no data-key indirection to re-wrap, so the copy
    /// goes through the engine (schema as DDL, rows as SQL) into a sibling directory, which is then swapped in.
    /// </summary>
    private EncryptionRotationResult ReEncryptDirectoryDatabase(
        string dbPath,
        string currentPassword,
        string newPassword,
        DatabaseOptions options,
        DatabaseConfig? config)
    {
        var fullPath = Path.GetFullPath(dbPath);
        var cryptoFile = Path.Combine(fullPath, ".crypto");
        if (File.Exists(cryptoFile))
        {
            return RewrapDirectoryBootstrap(cryptoFile, currentPassword, newPassword, options);
        }

        var tempPath = fullPath + ".reencrypt-" + Guid.NewGuid().ToString("N");
        var backupPath = fullPath + ".reencrypt-old-" + Guid.NewGuid().ToString("N");

        IDatabase? source = null;
        IDatabase? target = null;
        try
        {
            source = new Database(services, fullPath, currentPassword, isReadOnly: false, config ?? options.DatabaseConfig);
            target = new Database(services, tempPath, newPassword, isReadOnly: false, config ?? options.DatabaseConfig);

            var statistics = LogicalDatabaseCopy.Copy(source, target);

            (target as IDisposable)?.Dispose();
            target = null;
            (source as IDisposable)?.Dispose();
            source = null;

            MoveDirectoryOrThrow(fullPath, backupPath);
            try
            {
                MoveDirectoryOrThrow(tempPath, fullPath);
            }
            catch
            {
                Directory.Move(backupPath, fullPath); // put the original back before surfacing the failure
                throw;
            }

            TryDeleteDirectory(backupPath);

            return new EncryptionRotationResult
            {
                Operation = EncryptionRotationOperation.PasswordChanged,
                BlocksReEncrypted = statistics.Tables,
                Success = true,
            };
        }
        catch (Exception exception)
        {
            (target as IDisposable)?.Dispose();
            (source as IDisposable)?.Dispose();
            TryDeleteDirectory(tempPath);

            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                exception.Message);
        }
    }

    /// <summary>
    /// O(1) password change for a directory with a <c>.crypto</c> bootstrap (issue #767): re-wraps the same DEK
    /// under the new password; the data files are untouched.
    /// </summary>
    private static EncryptionRotationResult RewrapDirectoryBootstrap(
        string cryptoFile, string currentPassword, string newPassword, DatabaseOptions options)
    {
        try
        {
            var bootstrap = CryptoBootstrap.Parse(File.ReadAllBytes(cryptoFile));
            var wraps = bootstrap.Wraps.ToList();
            var index = wraps.FindIndex(static wrap => wrap.Salt.Length > 0 && wrap.WrappedKey.Length > 0);
            if (index < 0)
            {
                return EncryptionRotationResult.Failed(
                    EncryptionRotationOperation.PasswordChanged, "The .crypto bootstrap has no password wrap.");
            }

            var dek = CryptoEnvelope.UnwrapPasswordWrap(bootstrap, wraps[index], currentPassword);
            try
            {
                wraps[index] = CryptoEnvelope.CreatePasswordWrap(
                    bootstrap,
                    newPassword,
                    bootstrap.KdfSuite,
                    options.EncryptionKeyDerivationIterations,
                    dek,
                    wraps[index].Recipient);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
            }

            Services.AtomicFile.WriteAllBytes(cryptoFile, (bootstrap with { Wraps = wraps }).Serialize());
            return new EncryptionRotationResult
            {
                Operation = EncryptionRotationOperation.PasswordChanged,
                BlocksReEncrypted = 0,
                Success = true,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or InvalidDataException or CryptoAgilityException)
        {
            return EncryptionRotationResult.Failed(EncryptionRotationOperation.PasswordChanged, ex.Message);
        }
    }

    /// <summary>
    /// Renames a database directory, turning Windows' bare "Access to the path '&lt;dir&gt;' is denied" into an
    /// actionable message. A persistent refusal means a file inside the directory is open — issue #663 was a
    /// directory database whose table files outlived <c>DisposeAsync</c> — and a caller reading a <c>Failed</c>
    /// result needs to know that closing the handles is the fix, not that the swap logic is broken.
    /// <para>
    /// The move is retried a few times because Windows reports the same <c>ERROR_ACCESS_DENIED</c> for a transient
    /// reason: a directory whose files were just written is routinely held for a moment by a scanner or the search
    /// indexer. That case was measured at ~1 in 200 rotations of freshly written databases on a busy machine, with no
    /// file left open by the engine (every file in the directory could be opened exclusively immediately afterwards).
    /// Genuinely open handles still end in the message below once the attempts are spent.
    /// </para>
    /// </summary>
    /// <summary>How many times a directory rename is attempted before the refusal is surfaced.</summary>
    internal const int DirectorySwapAttempts = 4;

    private static void MoveDirectoryOrThrow(string source, string target) =>
        MoveWithRetry(Directory.Move, source, target, DirectorySwapAttempts, Thread.Sleep);

    /// <summary>
    /// Runs <paramref name="move"/> up to <paramref name="attempts"/> times, pausing <paramref name="pause"/>
    /// milliseconds between attempts, and turns a persistent refusal into the actionable <see cref="IOException"/>
    /// documented on <see cref="MoveDirectoryOrThrow"/>.
    /// <para>
    /// Split from the filesystem call on purpose: the retry contract is the part worth a unit test, and a real scanner
    /// holding a directory for an unpredictable moment is not something a test can schedule. The engine-level cases in
    /// <c>DirectoryDisposeReleaseTests</c> cover the real path.
    /// </para>
    /// </summary>
    internal static void MoveWithRetry(
        Action<string, string> move,
        string source,
        string target,
        int attempts,
        Action<int> pause)
    {
        ArgumentNullException.ThrowIfNull(move);
        ArgumentNullException.ThrowIfNull(pause);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);

        Exception? lastFailure = null;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                move(source, target);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lastFailure = exception;
                if (attempt < attempts)
                {
                    // Short and bounded: a real lock (a handle this process or another one forgot) does not clear.
                    pause(25 * attempt);
                }
            }
        }

        throw new IOException(
            $"The database directory '{source}' could not be swapped because a file inside it is still open in this "
            + "or another process. Close every open database handle and retry the password change.",
            lastFailure);
    }

    private static void TryDeleteDirectory(string path)
    {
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
}
