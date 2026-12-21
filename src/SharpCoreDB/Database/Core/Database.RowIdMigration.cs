// <copyright file="Database.RowIdMigration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using SharpCoreDB.Constants;
using SharpCoreDB.DataStructures;

/// <summary>
/// Directory-storage row identity migration (spec 010 Phase 5): pre-existing keyless tables already carry the
/// hidden ULID <c>_rowid</c>; this adds and backfills the persisted virtual integer rowid when requested.
/// </summary>
public partial class Database
{
    /// <summary>
    /// Migrates the keyless tables of the directory database (see
    /// <see cref="RowIdMigrationExtensions.MigrateKeylessRowIds"/>).
    /// </summary>
    /// <param name="options">Migration options.</param>
    /// <returns>The migration report.</returns>
    /// <exception cref="InvalidOperationException">The database is read-only.</exception>
    public RowIdMigrationReport MigrateKeylessRowIds(RowIdMigrationOptions? options = null)
    {
        if (isReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate rowid columns in a read-only database.");
        }

        options ??= new RowIdMigrationOptions();
        int scanned = 0;
        int migrated = 0;
        int virtualBackfilled = 0;
        var migratedTables = new List<string>();

        foreach (var table in tables.Values.OfType<Table>())
        {
            scanned++;
            if (!table.HasInternalRowId)
            {
                // An explicit primary key (including INTEGER PRIMARY KEY) already defines row identity.
                continue;
            }

            if (!options.AddVirtualIntegerRowId)
            {
                continue;
            }

            int filled = EnsureVirtualRowIdColumn(table, out bool changed);
            if (!changed)
            {
                continue;
            }

            virtualBackfilled += filled;
            migrated++;
            migratedTables.Add(table.Name);
        }

        if (migrated > 0)
        {
            SaveMetadata();
        }

        return new RowIdMigrationReport
        {
            TablesScanned = scanned,
            TablesMigrated = migrated,
            VirtualRowIdsBackfilled = virtualBackfilled,
            MigratedTables = migratedTables,
        };
    }

    private static int EnsureVirtualRowIdColumn(Table table, out bool changed)
    {
        changed = false;
        bool exists = table.Columns.Contains(
            PersistenceConstants.VirtualRowIdColumnName, StringComparer.OrdinalIgnoreCase);
        bool needsRewrite = table.StorageMode == SharpCoreDB.Storage.Hybrid.StorageMode.Columnar || table.IsFixedWidthRecords;
        if (!exists && !needsRewrite)
        {
            throw new NotSupportedException(
                $"Table '{table.Name}' uses {table.StorageMode} storage; adding the hidden virtual rowid column " +
                "is only supported for columnar or fixed-width directory tables.");
        }

        var rows = table.SelectIncludingRowId(where: null, orderBy: null, asc: true, noEncrypt: false);
        long next = NextVirtualRowId(rows);
        int filled = 0;
        foreach (var row in rows)
        {
            if (row.TryGetValue(PersistenceConstants.VirtualRowIdColumnName, out var existing) &&
                existing is not null and not DBNull)
            {
                continue;
            }

            row[PersistenceConstants.VirtualRowIdColumnName] = next++;
            filled++;
        }

        if (!exists)
        {
            table.AddColumn(new ColumnDefinition
            {
                Name = PersistenceConstants.VirtualRowIdColumnName,
                DataType = "BIGINT",
                IsAutoIncrement = true,
                IsNotNull = true,
                Collation = CollationType.Binary,
            });
            changed = true;
        }

        if (filled > 0 || changed)
        {
            table.RewriteRecordsForSchemaChange(rows);
            changed = true;
        }

        return filled;
    }

    private static long NextVirtualRowId(List<Dictionary<string, object>> rows)
    {
        long max = 0;
        foreach (var row in rows)
        {
            if (row.TryGetValue(PersistenceConstants.VirtualRowIdColumnName, out var id) &&
                id is not null and not DBNull)
            {
                max = Math.Max(max, Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return max + 1;
    }
}
