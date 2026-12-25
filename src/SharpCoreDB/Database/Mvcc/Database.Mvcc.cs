// <copyright file="Database.Mvcc.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The multi-writer seam of <see cref="Database"/> (requirement R-CW, <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>,
/// phase 2b-2 slice 3). A database opened with <see cref="ConcurrencyMode.MultiWriter"/> keeps its rows on an
/// <see cref="IMvccStore"/> — one log beside the database — and its tables are <c>MvccTable</c>s on it. The SQL layer
/// does not change: both are <see cref="ITable"/>. The mode is read from <see cref="DatabaseConfig.ConcurrencyMode"/>
/// at open and never changes for the life of the instance; a single-writer database never creates the store.
/// </summary>
public partial class Database
{
    /// <summary>The MVCC log's file name inside a multi-writer database directory.</summary>
    internal const string MvccLogFileName = "mvcc.log";

    /// <summary>
    /// The layout marker of a multi-writer database directory (requirement R-CW, phase 4 readiness): its presence says
    /// the database's rows live in the MVCC store, so a single-writer open is refused instead of reading the
    /// single-writer record files — which hold none of the rows — and reporting an empty database.
    /// </summary>
    internal const string MvccLayoutMarkerFileName = "mvcc.layout";

    /// <summary>What the layout marker says about the database.</summary>
    internal const string MvccLayoutMarkerText = "SharpCoreDB concurrency=MultiWriter layout=mvcc-log-1\n";

    private IMvccStore? _mvccStore;

    /// <summary>
    /// Records a multi-writer database's layout in its directory, and refuses to open one as SingleWriter (requirement
    /// R-CW, phase 4 readiness — <c>docs/storage/MVCC_ENGINE_DESIGN.md</c> §6 "Phase 4 readiness").
    /// <para>
    /// The mode is a config choice, not something the single-writer engine can read back from the data files: a
    /// multi-writer table has no record file, so a build (or a config) that opens the directory as SingleWriter would
    /// load the table descriptors, find no rows, and report an empty database. The marker — and the store's log beside
    /// it, for a directory that predates the marker — turns that silent "no data" into a refusal that names the mode.
    /// </para>
    /// </summary>
    private void EnsureConcurrencyLayout()
    {
        if (_storageProvider is not null)
        {
            return;   // single-file: MultiWriter was refused in the constructor, and the layout has no directory
        }

        var marker = Path.Combine(_dbPath, MvccLayoutMarkerFileName);
        if (ConcurrencyMode == ConcurrencyMode.MultiWriter)
        {
            if (!isReadOnly && !DatabaseFileLock.LockFileExists(marker))
            {
                File.WriteAllText(marker, MvccLayoutMarkerText);
            }

            return;
        }

        if (DatabaseFileLock.LockFileExists(marker) || DatabaseFileLock.LockFileExists(Path.Combine(_dbPath, MvccLogFileName)))
        {
            throw new InvalidOperationException(
                $"The database at '{_dbPath}' is a ConcurrencyMode.MultiWriter database — its rows live in the MVCC " +
                $"store ('{MvccLogFileName}'), not in single-writer record files. Open it with " +
                "DatabaseConfig.ConcurrencyMode = ConcurrencyMode.MultiWriter; opened as SingleWriter it would read " +
                "an empty database.");
        }
    }

    /// <inheritdoc />
    public ConcurrencyMode ConcurrencyMode => config?.ConcurrencyMode ?? ConcurrencyMode.SingleWriter;

    /// <inheritdoc />
    public IMvccStore MvccStore
    {
        get
        {
            if (ConcurrencyMode != ConcurrencyMode.MultiWriter)
            {
                throw new InvalidOperationException(
                    "This database is ConcurrencyMode.SingleWriter: it has no MVCC store. Open it with " +
                    "DatabaseConfig.ConcurrencyMode = ConcurrencyMode.MultiWriter.");
            }

            return _mvccStore ??= new MvccStore(Path.Combine(_dbPath, MvccLogFileName));
        }
    }

    /// <summary>
    /// Rebuilds a multi-writer table from the descriptor the metadata document carries (the reopen path): the schema
    /// goes through <see cref="MvccTable.ApplySchema"/>, the way <c>CREATE TABLE</c> applies it.
    /// </summary>
    /// <param name="descriptor">The persisted descriptor.</param>
    /// <returns>The table on the database's MVCC store.</returns>
    private MvccTable CreateMvccTable(Table descriptor)
    {
        var factory = new MvccTableFactory(MvccStore);
        var table = (MvccTable)factory.CreateTable(descriptor.Name, isReadOnly, config);
        table.Name = descriptor.Name;
        table.CreateSql = descriptor.CreateSql;
        table.ApplySchema(ToMvccSchema(descriptor));
        return table;
    }

    /// <summary>The persisted descriptor as the schema a multi-writer table applies, parallel lists padded.</summary>
    /// <param name="descriptor">The persisted descriptor.</param>
    /// <returns>The schema.</returns>
    private static TableSchemaDefinition ToMvccSchema(Table descriptor)
    {
        var columns = descriptor.Columns?.Count ?? 0;
        return new TableSchemaDefinition
        {
            Columns = Copy(descriptor.Columns),
            ColumnTypes = Copy(descriptor.ColumnTypes),
            IsAuto = Pad(descriptor.IsAuto, columns, static () => false),
            IsNotNull = Pad(descriptor.IsNotNull, columns, static () => false),
            DefaultValues = Pad(descriptor.DefaultValues, columns, static () => (object?)null),
            DefaultExpressions = Pad(descriptor.DefaultExpressions, columns, static () => (string?)null),
            ColumnCheckExpressions = Pad(descriptor.ColumnCheckExpressions, columns, static () => (string?)null),
            GeneratedColumnExpressions = descriptor.GeneratedColumnExpressions is { Count: > 0 } generated
                ? [.. generated]
                : null,
            ColumnGenerationKinds = descriptor.ColumnGenerationKinds is { Count: > 0 } kinds
                ? [.. kinds]
                : null,
            TableCheckConstraints = Copy(descriptor.TableCheckConstraints),
            TableCheckConstraintNames = Copy(descriptor.TableCheckConstraintNames),
            ForeignKeys = Copy(descriptor.ForeignKeys),
            UniqueConstraints = Copy(descriptor.UniqueConstraints),
            ColumnCollations = Pad(descriptor.ColumnCollations, columns, static () => CollationType.Binary),
            ColumnLocaleNames = Pad(descriptor.ColumnLocaleNames, columns, static () => (string?)null),
            PrimaryKeyIndex = descriptor.PrimaryKeyIndex,
            HasInternalRowId = descriptor.HasInternalRowId,
            StorageMode = descriptor.StorageMode,
            DataFilePath = descriptor.DataFile,
        };
    }

    private static List<T> Copy<T>(List<T>? source) => source is null ? [] : [.. source];

    private static List<T> Pad<T>(List<T>? source, int count, Func<T> fill)
    {
        List<T> padded = source is null ? [] : [.. source];
        while (padded.Count < count)
        {
            padded.Add(fill());
        }

        return padded;
    }

    /// <summary>Disposes the MVCC store, if this database opened one.</summary>
    private void DisposeMvccStore() => _mvccStore?.Dispose();
}
