// <copyright file="MetadataProjection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Interfaces;

/// <summary>
/// The one place an <see cref="ITable"/> becomes client-facing metadata (<see cref="TableInfo"/> /
/// <see cref="ColumnInfo"/>), so directory and single-file storage cannot describe the same DDL differently.
/// Issue #546: both <c>Database.Metadata.cs</c> and the single-file database built these records by hand and
/// neither reported primary-key, unique, auto-increment or default information.
/// </summary>
internal static class MetadataProjection
{
    /// <summary>Describes a table, including its key identity.</summary>
    /// <param name="name">The name the table is registered under.</param>
    /// <param name="table">The table.</param>
    /// <returns>The table metadata.</returns>
    internal static TableInfo DescribeTable(string name, ITable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var columns = table.Columns;
        List<string> primaryKey = [];
        foreach (var ordinal in KeyOrdinals(table, out _))
        {
            if (ordinal >= 0 && ordinal < columns.Count)
            {
                primaryKey.Add(columns[ordinal]);
            }
        }

        // The UNIQUE that holds a directory table's composite key is that key, not a constraint of its own.
        int compositeKey = SharpCoreDB.Services.TableKeyAlterations.CompositeKeyUniqueIndex(table);
        List<IReadOnlyList<string>> uniqueConstraints = new(table.UniqueConstraints.Count);
        for (int i = 0; i < table.UniqueConstraints.Count; i++)
        {
            if (i != compositeKey)
            {
                uniqueConstraints.Add([.. table.UniqueConstraints[i]]);
            }
        }

        return new TableInfo
        {
            Name = name,
            Type = "TABLE",
            PrimaryKeyColumns = primaryKey,
            UniqueConstraints = uniqueConstraints,
            RowIdColumn = table.HasInternalRowId
                ? SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName
                : null,
        };
    }

    /// <summary>Describes a table's columns.</summary>
    /// <param name="tableName">The name the table is registered under.</param>
    /// <param name="table">The table.</param>
    /// <param name="includeHidden">Whether to include the internal <c>_rowid</c> column.</param>
    /// <returns>One record per column, in storage order.</returns>
    internal static List<ColumnInfo> DescribeColumns(string tableName, ITable table, bool includeHidden)
    {
        ArgumentNullException.ThrowIfNull(table);

        var columns = table.Columns;
        var types = table.ColumnTypes;
        var collations = table.ColumnCollations;
        var isNotNull = table.IsNotNull;
        var isAuto = table.IsAuto;
        var defaults = table.DefaultValues;
        var defaultExpressions = table.DefaultExpressions;
        var uniqueConstraints = table.UniqueConstraints;
        var primaryKeyOrdinals = KeyOrdinals(table, out bool declaredKey);

        // The columns of a composite key are NOT NULL, as PostgreSQL and the SQL standard define a PRIMARY KEY; neither
        // layout records the flag for the table-level PRIMARY KEY (a, b) form, and directory storage keeps that key as a
        // UNIQUE. A single-column table-level key keeps the nullability it has always reported.
        bool compositeKey = declaredKey && primaryKeyOrdinals.Count > 1;

        List<ColumnInfo> list = new(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            // ✅ AUTO-ROWID: the internal ULID key is invisible in schema discovery by default, as SQLite's
            // rowid is in PRAGMA table_info. GetColumnsIncludingHidden() returns it.
            bool isHidden = (table.HasInternalRowId &&
                    string.Equals(columns[i], SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.Ordinal)) ||
                SharpCoreDB.Constants.PersistenceConstants.IsVirtualRowIdColumnName(columns[i]);

            if (isHidden && !includeHidden)
            {
                continue;
            }

            var collation = i < collations.Count ? collations[i] : CollationType.Binary;

            list.Add(WithGeneration(table, i, new ColumnInfo
            {
                Table = tableName,
                Name = columns[i],
                DataType = (i < types.Count ? types[i] : DataType.String).ToString(),
                Ordinal = i,
                IsNullable = !isHidden && !(i < isNotNull.Count && isNotNull[i]) && !(compositeKey && primaryKeyOrdinals.Contains(i)),
                Collation = collation == CollationType.Binary ? null : collation.ToString().ToUpperInvariant(),
                IsHidden = isHidden,
                IsPrimaryKey = primaryKeyOrdinals.Contains(i),
                IsUnique = HasSingleColumnUnique(uniqueConstraints, columns[i]),
                IsAutoIncrement = i < isAuto.Count && isAuto[i],
                DefaultValue = i < defaults.Count ? defaults[i] : null,
                DefaultExpression = i < defaultExpressions.Count ? defaultExpressions[i] : null,
            }));
        }

        return list;
    }

    /// <summary>
    /// Adds a column's computed-column or identity description (issue #874): the expression and storage keyword of a
    /// computed column, or the generation, start and increment of an identity column. A plain <c>AUTOINCREMENT</c> key
    /// stays <see cref="ColumnInfo.IsAutoIncrement"/> only.
    /// </summary>
    private static ColumnInfo WithGeneration(ITable table, int ordinal, ColumnInfo column)
    {
        var kind = ColumnGenerationKind.At(table.ColumnGenerationKinds, ordinal);
        var expressions = table.GeneratedColumnExpressions;
        var expression = ordinal < expressions.Count ? expressions[ordinal] : null;
        if (!string.IsNullOrEmpty(expression))
        {
            return column with
            {
                IsGenerated = true,
                GenerationExpression = expression,
                GeneratedStorage = ColumnGenerationKind.StorageOf(kind),
            };
        }

        if (column.IsAutoIncrement && ColumnGenerationKind.IdentityGenerationOf(kind) is { } generation)
        {
            var seeds = table.AutoIncrementSeeds;
            var steps = table.AutoIncrementSteps;
            return column with
            {
                IsIdentity = true,
                IdentityGeneration = generation,
                IdentityStart = ordinal < seeds.Count ? seeds[ordinal] : 1,
                IdentityIncrement = ordinal < steps.Count ? steps[ordinal] : 1,
            };
        }

        return column;
    }

    /// <summary>
    /// Describes a table's indexes for <see cref="IMetadataProvider.GetIndexes"/>, so directory and single-file storage
    /// report the same indexes for the same DDL.
    /// </summary>
    /// <param name="tableName">The name the table is registered under.</param>
    /// <param name="table">The table.</param>
    /// <returns>One record per indexed column.</returns>
    internal static List<IndexDescriptor> DescribeIndexes(string tableName, ITable table)
    {
        // The key is reported with IsPrimaryKey set: IndexCatalog puts it first, and a tool needs to tell the key apart
        // from a UNIQUE index on the same columns.
        return IndexCatalog.DescribeWithKey(table)
            .Select(index => new IndexDescriptor
            {
                Table = tableName,
                Name = index.IndexName,
                Column = index.ColumnName,
                Kind = index.IndexType,
                IsUnique = index.IsUnique,
                IsPrimaryKey = index.IsPrimaryKey,
            })
            .ToList();
    }

    /// <summary>
    /// The ordinals of a table's key columns as metadata reports them: the declared key — every column of a composite
    /// key, also on directory storage, which stores one as a UNIQUE over its columns beside the hidden row id — or, for
    /// a table without a declared key, the storage key (the hidden <c>_rowid</c>).
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="declared">Whether the ordinals are a declared key rather than the hidden row id.</param>
    /// <returns>The key ordinals, in key order.</returns>
    internal static IReadOnlyList<int> KeyOrdinals(ITable table, out bool declared)
    {
        ArgumentNullException.ThrowIfNull(table);

        int compositeKey = SharpCoreDB.Services.TableKeyAlterations.CompositeKeyUniqueIndex(table);
        if (compositeKey >= 0)
        {
            var columns = table.Columns;
            declared = true;
            return [.. table.UniqueConstraints[compositeKey].Select(name => columns.FindIndex(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)))];
        }

        declared = !table.HasInternalRowId && table.PrimaryKeyOrdinals.Count > 0;
        return table.PrimaryKeyOrdinals;
    }

    /// <summary>
    /// Describes a database's stored procedures (issue #658), so directory and single-file storage cannot report the
    /// same procedure differently — the same reason <see cref="DescribeTable"/> exists for tables.
    /// </summary>
    /// <param name="definitions">The engine's procedure definitions.</param>
    /// <returns>One record per procedure, ordered by name (case-insensitive).</returns>
    internal static List<ProcedureInfo> DescribeProcedures(
        IEnumerable<SharpCoreDB.Services.StoredProcedureDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        List<ProcedureInfo> list = [];
        foreach (var definition in definitions.OrderBy(
            static procedure => procedure.Name,
            StringComparer.OrdinalIgnoreCase))
        {
            List<ProcedureParameterInfo> parameters = new(definition.Parameters.Count);
            foreach (var parameter in definition.Parameters)
            {
                parameters.Add(new ProcedureParameterInfo(parameter.Name, parameter.TypeName, parameter.Mode));
            }

            list.Add(new ProcedureInfo
            {
                Name = definition.Name,
                Parameters = parameters,
                Body = definition.Body,
            });
        }

        return list;
    }

    /// <summary>
    /// Describes a database's sequences (issue #874), so directory storage, single-file storage and
    /// <c>information_schema.sequences</c> cannot report the same sequence differently. A name with a dot
    /// (<c>sales.seq</c>) is split at its first dot into schema and local name, as <c>information_schema.tables</c>
    /// splits a qualified table name; any other name lives in the default schema, <c>public</c>.
    /// </summary>
    /// <param name="definitions">The engine's sequence definitions.</param>
    /// <returns>One record per sequence, ordered by name (case-insensitive).</returns>
    internal static List<SequenceInfo> DescribeSequences(
        IEnumerable<SharpCoreDB.Services.SequenceDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        List<SequenceInfo> list = [];
        foreach (var definition in definitions.OrderBy(
            static sequence => sequence.Name,
            StringComparer.OrdinalIgnoreCase))
        {
            var name = definition.Name;
            var (schema, localName) = QualifiedName.Split(name);
            list.Add(new SequenceInfo
            {
                Name = name,
                Schema = schema,
                LocalName = localName,
                StartWith = definition.StartWith,
                IncrementBy = definition.IncrementBy,
                CurrentValue = definition.CurrentValue,
            });
        }

        return list;
    }

    private static bool HasSingleColumnUnique(List<List<string>> constraints, string column)
    {
        foreach (var constraint in constraints)
        {
            if (constraint.Count == 1 && string.Equals(constraint[0], column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
