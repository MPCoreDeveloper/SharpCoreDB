// <copyright file="RowIdMigration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using SharpCoreDB.Interfaces;

/// <summary>
/// Options for migrating pre-existing keyless tables to the row identity columns of spec 010 (Phase 5).
/// The hidden ULID <c>_rowid</c> is added to keyless single-file tables when it is missing; the persisted
/// virtual integer rowid (<c>__scdb_vrowid</c>) is only added/backfilled when requested here.
/// </summary>
public sealed class RowIdMigrationOptions
{
    /// <summary>
    /// Gets whether the hidden persisted virtual integer rowid mapping (<c>__scdb_vrowid</c>) should be added
    /// to keyless tables and backfilled for their existing rows. Default: <see langword="false"/>.
    /// </summary>
    public bool AddVirtualIntegerRowId { get; init; }
}

/// <summary>
/// Outcome of <see cref="RowIdMigrationExtensions.MigrateKeylessRowIds(IDatabase, RowIdMigrationOptions?)"/>.
/// </summary>
public sealed class RowIdMigrationReport
{
    /// <summary>Gets the number of tables inspected.</summary>
    public int TablesScanned { get; init; }

    /// <summary>Gets the number of tables whose schema or rowid mapping changed.</summary>
    public int TablesMigrated { get; init; }

    /// <summary>Gets the number of rows that received a newly generated ULID <c>_rowid</c>.</summary>
    public int UlidRowIdsBackfilled { get; init; }

    /// <summary>Gets the number of rows that received a persisted virtual integer rowid.</summary>
    public int VirtualRowIdsBackfilled { get; init; }

    /// <summary>Gets the names of the tables that were migrated.</summary>
    public IReadOnlyList<string> MigratedTables { get; init; } = [];
}

/// <summary>
/// Public entry point for migrating pre-existing keyless tables to the hidden rowid columns on both storage
/// layouts (spec 010 Phase 5). Safe to call repeatedly: already migrated tables are left untouched.
/// </summary>
public static class RowIdMigrationExtensions
{
    /// <summary>
    /// Migrates the keyless tables of the database: adds the hidden ULID <c>_rowid</c> where a legacy
    /// single-file table still lacks it and, when <see cref="RowIdMigrationOptions.AddVirtualIntegerRowId"/>
    /// is set, adds/backfills <c>__scdb_vrowid</c>. Directory tables already carry the hidden ULID.
    /// </summary>
    /// <param name="database">The open database.</param>
    /// <param name="options">Migration options; defaults to ULID-only migration.</param>
    /// <returns>A report of the tables and rows changed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The database is read-only.</exception>
    /// <exception cref="NotSupportedException">The database implementation is not a SharpCoreDB storage engine.</exception>
    public static RowIdMigrationReport MigrateKeylessRowIds(
        this IDatabase database,
        RowIdMigrationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database switch
        {
            Database directory => directory.MigrateKeylessRowIds(options),
            SingleFileDatabase singleFile => singleFile.MigrateKeylessRowIds(options),
            _ => throw new NotSupportedException(
                "Rowid migration is supported for SharpCoreDB directory and single-file databases."),
        };
    }
}
