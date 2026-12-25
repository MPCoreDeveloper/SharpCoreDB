// <copyright file="DatabaseFactory.ConcurrencyMode.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.IO;
using SharpCoreDB.Interfaces;

/// <summary>
/// The outcome of <see cref="DatabaseFactory.ConvertToMultiWriter"/> (follow-up on issue #926).
/// </summary>
public sealed record MultiWriterConversionResult
{
    /// <summary>Gets a value indicating whether the database was converted.</summary>
    public bool Success { get; init; }

    /// <summary>Gets what happened, or why the conversion was refused.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Gets how many tables were copied into the MVCC store.</summary>
    public int Tables { get; init; }

    /// <summary>Gets how many rows were copied.</summary>
    public long Rows { get; init; }

    /// <summary>A failed result.</summary>
    /// <param name="message">Why the conversion did not happen.</param>
    /// <returns>The result.</returns>
    public static MultiWriterConversionResult Failed(string message) => new() { Success = false, Message = message };
}

public partial class DatabaseFactory
{
    /// <summary>
    /// Converts an existing single-writer directory database into a <see cref="ConcurrencyMode.MultiWriter"/> one
    /// (the follow-up the refusal of issue #926 names: "converting an existing database to MultiWriter is not supported yet").
    /// <para>
    /// The schema and rows are copied through <see cref="LogicalDatabaseCopy"/> — schema as DDL, rows as SQL — into a
    /// fresh multi-writer database in a sibling directory, which is then swapped in for the original the way
    /// <see cref="ChangePassword"/> swaps a directory. The single-writer record files cannot stay in the directory (the
    /// multi-writer guard refuses a directory that still holds them), so the swap retires them; a conversion that fails
    /// leaves the original untouched. A multi-writer table refuses <c>AUTOINCREMENT</c> / <c>IDENTITY</c> columns, so a
    /// source table that uses one fails the conversion with that reason and changes nothing.
    /// </para>
    /// </summary>
    /// <param name="dbPath">The directory database to convert.</param>
    /// <param name="masterPassword">The database's master password.</param>
    /// <param name="progress">Optional progress sink for long copies.</param>
    /// <returns>What was converted, or why it was refused.</returns>
    public MultiWriterConversionResult ConvertToMultiWriter(
        string dbPath,
        string masterPassword,
        IProgress<string>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        var fullPath = Path.GetFullPath(dbPath);

        if (File.Exists(fullPath) || fullPath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            return MultiWriterConversionResult.Failed(
                "ConcurrencyMode.MultiWriter is available for the directory layout only — a single-file (.scdb) " +
                "database keeps the single-writer engine.");
        }

        if (!Directory.Exists(fullPath))
        {
            return MultiWriterConversionResult.Failed($"The directory database at '{fullPath}' does not exist.");
        }

        if (File.Exists(Path.Combine(fullPath, Database.MvccLayoutMarkerFileName)) ||
            File.Exists(Path.Combine(fullPath, Database.MvccLogFileName)))
        {
            return MultiWriterConversionResult.Failed(
                $"The database at '{fullPath}' is already a ConcurrencyMode.MultiWriter database.");
        }

        var tempPath = fullPath + ".multiwriter-" + Guid.NewGuid().ToString("N");
        var backupPath = fullPath + ".multiwriter-old-" + Guid.NewGuid().ToString("N");

        IDatabase? source = null;
        IDatabase? target = null;
        try
        {
            source = new Database(
                services, fullPath, masterPassword, isReadOnly: false,
                config: new DatabaseConfig { ConcurrencyMode = ConcurrencyMode.SingleWriter });
            target = new Database(
                services, tempPath, masterPassword, isReadOnly: false,
                config: new DatabaseConfig { ConcurrencyMode = ConcurrencyMode.MultiWriter });

            var statistics = LogicalDatabaseCopy.Copy(source, target, progress);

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

            return new MultiWriterConversionResult
            {
                Success = true,
                Message = $"Converted '{fullPath}' to ConcurrencyMode.MultiWriter ({statistics.Tables} tables, {statistics.Rows} rows).",
                Tables = statistics.Tables,
                Rows = statistics.Rows,
            };
        }
        catch (Exception exception)
        {
            (target as IDisposable)?.Dispose();
            (source as IDisposable)?.Dispose();
            TryDeleteDirectory(tempPath);

            return MultiWriterConversionResult.Failed(exception.GetBaseException().Message);
        }
    }
}
