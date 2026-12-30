// <copyright file="Table.KeyConstraints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Constants;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Hybrid;

/// <summary>
/// Table partial — the storage side of <c>ALTER TABLE … ADD PRIMARY KEY</c> / <c>DROP CONSTRAINT</c> on directory
/// storage (issue #874 follow-up).
/// <para>
/// A table created without a key stores the hidden ULID <c>_rowid</c> as its storage key; one created with a
/// single-column key stores that column. Adding or dropping the key therefore changes the stored record shape, so both
/// conversions read every row under the old layout first and rewrite the data file under the new one — the same
/// read-then-rewrite path <c>ALTER TABLE … ADD/DROP COLUMN</c> uses (<see cref="RewriteRecordsForSchemaChange"/>). Only
/// the columnar engine has that path; a page-based or hybrid table refuses the conversion rather than risk its data.
/// </para>
/// </summary>
public partial class Table
{
    /// <summary>
    /// Makes <paramref name="keyColumn"/> the table's primary key, as <c>CREATE TABLE … PRIMARY KEY</c> would have: the
    /// hidden <c>_rowid</c> (and the virtual integer rowid, when present) leave the table, the column becomes the storage
    /// key and NOT NULL, and the stored rows are rewritten without the row id. The caller has validated that the stored
    /// values are unique and not NULL.
    /// </summary>
    /// <param name="keyColumn">The new key column.</param>
    /// <exception cref="InvalidOperationException">The table is not a keyless columnar table.</exception>
    internal void PromoteToPrimaryKey(string keyColumn)
    {
        EnsureRewritableForKeyChange("ADD PRIMARY KEY");
        if (!HasInternalRowId)
        {
            throw new InvalidOperationException($"multiple primary keys for table \"{Name}\" are not allowed");
        }

        var rows = Select();
        var snapshot = CaptureKeySchema();
        try
        {
            int virtualRowId = Columns.FindIndex(PersistenceConstants.IsVirtualRowIdColumnName);
            if (virtualRowId >= 0)
            {
                RemoveColumnSchemaAt(virtualRowId);
            }

            RemoveColumnSchemaAt(0);
            ShiftAutoIncrementCounters(-1);
            HasInternalRowId = false;
            PrimaryKeyIndex = Columns.FindIndex(c => c.Equals(keyColumn, StringComparison.OrdinalIgnoreCase));
            IsNotNull[PrimaryKeyIndex] = true;
            Index = new BTree<string, long>(CollationAt(PrimaryKeyIndex));
            InvalidateSchemaCaches();
            RewriteRecordsForSchemaChange(rows);
        }
        catch
        {
            RestoreKeySchema(snapshot);
            throw;
        }
    }

    /// <summary>
    /// Drops the table's single-column primary key, as a table created without one is stored: the hidden ULID
    /// <c>_rowid</c> becomes the storage key again, with a new value per row, and the stored rows are rewritten. The former
    /// key column keeps its values and its NOT NULL.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table has no declared single-column key, or is not columnar.</exception>
    internal void DemoteToRowIdKey()
    {
        EnsureRewritableForKeyChange("DROP CONSTRAINT");
        if (HasInternalRowId || PrimaryKeyIndex < 0)
        {
            throw new InvalidOperationException($"Table '{Name}' has no primary key column to drop.");
        }

        var rows = Select();
        var snapshot = CaptureKeySchema();
        try
        {
            InsertRowIdSchema();
            ShiftAutoIncrementCounters(1);
            HasInternalRowId = true;
            PrimaryKeyIndex = 0;
            Index = new BTree<string, long>(CollationType.Binary);
            InvalidateSchemaCaches();
            RewriteRecordsForSchemaChange(rows);
        }
        catch
        {
            RestoreKeySchema(snapshot);
            throw;
        }
    }

    /// <summary>
    /// Re-registers the automatic indexes of the UNIQUE constraints after one is dropped. The indexes are named by the
    /// constraint's position (<c>sqlite_autoindex_&lt;table&gt;_&lt;n&gt;</c>), so dropping one renumbers the rest; and an
    /// index registration is per column, so a declared index on the same column is registered again afterwards. Every
    /// automatic name of this table is matched, whatever table name it carries: CREATE TABLE registers the indexes
    /// before the table is named.
    /// </summary>
    internal void ResetUniqueConstraintIndexes()
    {
        const string prefix = "sqlite_autoindex_";
        var automatic = this.indexNameToColumn.Where(entry => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var affectedColumns = new HashSet<string>(automatic.Select(entry => entry.Value), StringComparer.OrdinalIgnoreCase);
        var sharing = this.indexNameToColumn.Where(entry => affectedColumns.Contains(entry.Value)).Select(entry => entry.Key).ToList();
        foreach (var indexName in sharing)
        {
            RemoveHashIndex(indexName);
        }

        EnsureUniqueConstraintIndexes();
        foreach (var definition in RegisteredIndexDefinitions.Where(definition =>
                     definition.Columns is { Count: 1 } columns && affectedColumns.Contains(columns[0])))
        {
            ApplyIndexDefinition(definition);
        }
    }

    private void EnsureRewritableForKeyChange(string operation)
    {
        if (StorageMode != StorageMode.Columnar)
        {
            throw new InvalidOperationException(
                $"ALTER TABLE ... {operation} on table '{Name}' changes its storage key, which is supported for COLUMNAR tables " +
                $"only; this table uses {StorageMode} storage.");
        }
    }

    private CollationType CollationAt(int ordinal) =>
        ordinal >= 0 && ordinal < ColumnCollations.Count ? ColumnCollations[ordinal] : CollationType.Binary;

    /// <summary>Removes one column from every per-column schema list (the shape <see cref="DropColumn"/> edits).</summary>
    private void RemoveColumnSchemaAt(int idx)
    {
        Columns.RemoveAt(idx);
        ColumnTypes.RemoveAt(idx);
        RemoveAtIfPresent(IsAuto, idx);
        RemoveAtIfPresent(AutoIncrementSeeds, idx);
        RemoveAtIfPresent(AutoIncrementSteps, idx);
        RemoveAtIfPresent(IsNotNull, idx);
        RemoveAtIfPresent(DefaultValues, idx);
        RemoveAtIfPresent(DefaultExpressions, idx);
        RemoveAtIfPresent(ColumnCheckExpressions, idx);
        RemoveAtIfPresent(GeneratedColumnExpressions, idx);
        RemoveAtIfPresent(ColumnGenerationKinds, idx);
        RemoveAtIfPresent(ColumnCollations, idx);
        RemoveAtIfPresent(ColumnLocaleNames, idx);

        if (PrimaryKeyIndex > idx)
        {
            PrimaryKeyIndex--;
        }
    }

    /// <summary>Inserts the hidden ULID <c>_rowid</c> at ordinal 0 of every per-column schema list, as CREATE TABLE does.</summary>
    private void InsertRowIdSchema()
    {
        Columns.Insert(0, PersistenceConstants.InternalRowIdColumnName);
        ColumnTypes.Insert(0, DataType.Ulid);
        IsAuto.Insert(0, true);
        AutoIncrementSeeds.Insert(0, 1);
        AutoIncrementSteps.Insert(0, 1);
        IsNotNull.Insert(0, true);
        DefaultValues.Insert(0, null);
        DefaultExpressions.Insert(0, null);
        ColumnCheckExpressions.Insert(0, null);
        InsertAtStartIfPresent(GeneratedColumnExpressions);
        InsertAtStartIfPresent(ColumnGenerationKinds);
        ColumnCollations.Insert(0, CollationType.Binary);
        ColumnLocaleNames.Insert(0, null);
    }

    private static void RemoveAtIfPresent<T>(List<T> list, int idx)
    {
        if (idx < list.Count)
        {
            list.RemoveAt(idx);
        }
    }

    private static void InsertAtStartIfPresent(List<string?> list)
    {
        if (list.Count > 0)
        {
            list.Insert(0, null);
        }
    }

    /// <summary>The auto-increment counters are keyed by ordinal, so they follow a column inserted or removed at 0.</summary>
    private void ShiftAutoIncrementCounters(int delta)
    {
        var shifted = new Dictionary<int, long>(AutoIncrementCounters.Count);
        foreach (var (ordinal, value) in AutoIncrementCounters)
        {
            if (ordinal + delta >= 0)
            {
                shifted[ordinal + delta] = value;
            }
        }

        AutoIncrementCounters = shifted;
    }

    /// <summary>Drops every cache derived from the column list, after the key conversion changed it.</summary>
    private void InvalidateSchemaCaches()
    {
        _fixedWidthLayout = null;
        _cachedVariableSchema = null;
        _columnIndexCache = null;
        _cachedSchemaSignature = null;
        _isBenchmarkSchema = null;
        InvalidateVirtualRowIdCache();
        InvalidateIndexUsageMap();
    }

    /// <summary>Takes the full schema state for a DDL undo action (issue #1097: <c>DROP COLUMN</c> inside a transaction).</summary>
    /// <returns>The snapshot <see cref="RestoreDdlSchemaSnapshot"/> restores.</returns>
    internal KeySchemaSnapshot CaptureDdlSchemaSnapshot() => CaptureKeySchema();

    /// <summary>Restores the schema state captured before a DDL statement ran (issue #1097).</summary>
    /// <param name="snapshot">The snapshot from <see cref="CaptureDdlSchemaSnapshot"/>.</param>
    internal void RestoreDdlSchemaSnapshot(KeySchemaSnapshot snapshot) => RestoreKeySchema(snapshot);

    private KeySchemaSnapshot CaptureKeySchema() => new(
        [.. Columns], [.. ColumnTypes], [.. IsAuto], [.. AutoIncrementSeeds], [.. AutoIncrementSteps], [.. IsNotNull],
        [.. DefaultValues], [.. DefaultExpressions], [.. ColumnCheckExpressions], [.. GeneratedColumnExpressions],
        [.. ColumnGenerationKinds], [.. ColumnCollations], [.. ColumnLocaleNames], new Dictionary<int, long>(AutoIncrementCounters),
        [.. UniqueConstraints.Select(static constraint => new List<string>(constraint))], [.. ForeignKeys],
        PrimaryKeyIndex, HasInternalRowId, Index);

    private void RestoreKeySchema(KeySchemaSnapshot snapshot)
    {
        Columns = snapshot.Columns;
        ColumnTypes = snapshot.ColumnTypes;
        IsAuto = snapshot.IsAuto;
        AutoIncrementSeeds = snapshot.AutoIncrementSeeds;
        AutoIncrementSteps = snapshot.AutoIncrementSteps;
        IsNotNull = snapshot.IsNotNull;
        DefaultValues = snapshot.DefaultValues;
        DefaultExpressions = snapshot.DefaultExpressions;
        ColumnCheckExpressions = snapshot.ColumnCheckExpressions;
        GeneratedColumnExpressions = snapshot.GeneratedColumnExpressions;
        ColumnGenerationKinds = snapshot.ColumnGenerationKinds;
        ColumnCollations = snapshot.ColumnCollations;
        ColumnLocaleNames = snapshot.ColumnLocaleNames;
        AutoIncrementCounters = snapshot.AutoIncrementCounters;
        UniqueConstraints = snapshot.UniqueConstraints;
        ForeignKeys = snapshot.ForeignKeys;
        PrimaryKeyIndex = snapshot.PrimaryKeyIndex;
        HasInternalRowId = snapshot.HasInternalRowId;
        Index = snapshot.Index;
        InvalidateSchemaCaches();
    }

    internal sealed record KeySchemaSnapshot(
        List<string> Columns,
        List<DataType> ColumnTypes,
        List<bool> IsAuto,
        List<long> AutoIncrementSeeds,
        List<long> AutoIncrementSteps,
        List<bool> IsNotNull,
        List<object?> DefaultValues,
        List<string?> DefaultExpressions,
        List<string?> ColumnCheckExpressions,
        List<string?> GeneratedColumnExpressions,
        List<string?> ColumnGenerationKinds,
        List<CollationType> ColumnCollations,
        List<string?> ColumnLocaleNames,
        Dictionary<int, long> AutoIncrementCounters,
        List<List<string>> UniqueConstraints,
        List<ForeignKeyConstraint> ForeignKeys,
        int PrimaryKeyIndex,
        bool HasInternalRowId,
        IIndex<string, long> Index);
}
