// <copyright file="SqlParser.InformationSchema.Constraints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>
namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

/// <summary>
/// The constraint views of <c>information_schema</c>: <c>table_constraints</c>, <c>key_column_usage</c>,
/// <c>referential_constraints</c>, <c>constraint_column_usage</c> and <c>check_constraints</c>.
/// <para>
/// Up to this change the views were <b>recognised and answered empty</b> with their standard column list, so a client
/// — including the binary and WebSocket protocols, which run SQL — could not discover a primary key, a unique
/// constraint or a foreign key at all. They now read the engine's own model through
/// <see cref="TableConstraints"/>, the same reader behind the gRPC <c>GetSchema</c> RPC, the REST <c>/schema</c>
/// endpoint and the PostgreSQL-wire catalog (issue #546).
/// </para>
/// <para>
/// Constraint names use the deterministic scheme documented on <see cref="ConstraintDescriptor"/> — SQLite and this
/// engine keep no name for an unnamed constraint — so the name a client reads here is the same one every other
/// protocol reports.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>One table's constraint material, read once per view build.</summary>
    private readonly record struct TableConstraintMaterial(
        TableInfo Info,
        IReadOnlyList<ColumnInfo> Columns,
        ITable Table,
        IReadOnlyList<ConstraintDescriptor> Constraints);

    /// <summary>Every table's metadata and constraints, read once and shared by the five views.</summary>
    private sealed class ConstraintCatalog(
        List<TableInfo> tables,
        Dictionary<string, TableInfo> byName,
        List<TableConstraintMaterial> material)
    {
        public List<TableInfo> Tables { get; } = tables;

        public Dictionary<string, TableInfo> ByName { get; } = byName;

        public List<TableConstraintMaterial> Material { get; } = material;
    }

    /// <summary>Reads every table's metadata, columns and constraints — the common source of the five views.</summary>
    private ConstraintCatalog ReadConstraintCatalog()
    {
        List<TableInfo> tableInfos = new(this.tables.Count);
        Dictionary<string, TableInfo> byName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in this.tables)
        {
            var info = MetadataProjection.DescribeTable(pair.Key, pair.Value);
            tableInfos.Add(info);
            byName[info.Name] = info;
        }

        List<TableConstraintMaterial> material = new(tableInfos.Count);
        foreach (var info in tableInfos)
        {
            var table = this.tables[info.Name];
            var columns = MetadataProjection.DescribeColumns(info.Name, table, includeHidden: false);
            material.Add(new TableConstraintMaterial(
                info, columns, table, TableConstraints.Read(info, columns, table, tableInfos, name => this.tables.GetValueOrDefault(name))));
        }

        return new ConstraintCatalog(tableInfos, byName, material);
    }

    /// <summary>
    /// <c>information_schema.table_constraints</c>: one row per PRIMARY KEY, UNIQUE, FOREIGN KEY and CHECK
    /// constraint. NOT NULL is reported through <c>columns.is_nullable</c>, as the standard defines it.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaTableConstraintsRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var table in ReadConstraintCatalog().Material)
        {
            foreach (var constraint in table.Constraints)
            {
                if (constraint.Kind == ConstraintKind.NotNull)
                {
                    continue;
                }

                var row = NewInformationSchemaRow(InformationSchemaTableConstraintsColumns);
                row[ConstraintCatalogColumn] = catalog;
                row[ConstraintSchemaColumn] = InformationSchemaSchemaOf(table.Info.Name);
                row[ConstraintNameColumn] = constraint.Name;
                row[TableCatalogColumn] = catalog;
                SetInformationSchemaObjectName(row, table.Info.Name);
                row["constraint_type"] = constraint.SqlName;
                row["is_deferrable"] = "NO";
                row["initially_deferred"] = "NO";
                row["enforced"] = "YES";
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// <c>information_schema.key_column_usage</c>: the columns of every PRIMARY KEY, UNIQUE and FOREIGN KEY
    /// constraint, with their 1-based position in the constraint. For a foreign key,
    /// <c>position_in_unique_constraint</c> is the column's position in the referenced table's declared key when that
    /// key is known, else null.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaKeyColumnUsageRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        var constraints = ReadConstraintCatalog();
        foreach (var table in constraints.Material)
        {
            foreach (var constraint in table.Constraints)
            {
                if (constraint.Kind is not (ConstraintKind.PrimaryKey or ConstraintKind.Unique or ConstraintKind.ForeignKey))
                {
                    continue;
                }

                for (int i = 0; i < constraint.Columns.Count; i++)
                {
                    var row = NewInformationSchemaRow(InformationSchemaKeyColumnUsageColumns);
                    row[ConstraintCatalogColumn] = catalog;
                    row[ConstraintSchemaColumn] = InformationSchemaSchemaOf(table.Info.Name);
                    row[ConstraintNameColumn] = constraint.Name;
                    row[TableCatalogColumn] = catalog;
                    SetInformationSchemaObjectName(row, table.Info.Name);
                    row["column_name"] = constraint.Columns[i];
                    row["ordinal_position"] = i + 1;
                    row["position_in_unique_constraint"] = constraint.Kind == ConstraintKind.ForeignKey
                        ? ReferencedKeyPosition(constraints, constraint, i) ?? null!
                        : null!;
                    rows.Add(row);
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// <c>information_schema.referential_constraints</c>: one row per foreign key, naming the key it references and
    /// its update/delete rules.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaReferentialConstraintsRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var table in ReadConstraintCatalog().Material)
        {
            foreach (var constraint in table.Constraints)
            {
                if (constraint.Kind != ConstraintKind.ForeignKey)
                {
                    continue;
                }

                var row = NewInformationSchemaRow(InformationSchemaReferentialConstraintsColumns);
                row[ConstraintCatalogColumn] = catalog;
                row[ConstraintSchemaColumn] = InformationSchemaSchemaOf(table.Info.Name);
                row[ConstraintNameColumn] = constraint.Name;
                row["unique_constraint_catalog"] = constraint.ReferencedConstraint is null ? null! : catalog;
                row["unique_constraint_schema"] = constraint.ReferencedConstraint is null || constraint.ReferencedTable is null
                    ? null!
                    : InformationSchemaSchemaOf(constraint.ReferencedTable);
                row["unique_constraint_name"] = constraint.ReferencedConstraint ?? null!;
                row["match_option"] = "NONE";
                row["update_rule"] = constraint.OnUpdate;
                row["delete_rule"] = constraint.OnDelete;
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// <c>information_schema.constraint_column_usage</c>: the columns each constraint covers, for every constraint
    /// kind (including NOT NULL), so a client can resolve a constraint name back to its table and columns.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaConstraintColumnUsageRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var table in ReadConstraintCatalog().Material)
        {
            foreach (var constraint in table.Constraints)
            {
                foreach (var column in constraint.Columns)
                {
                    var row = NewInformationSchemaRow(InformationSchemaConstraintColumnUsageColumns);
                    row["table_catalog"] = catalog;
                    SetInformationSchemaObjectName(row, table.Info.Name);
                    row["column_name"] = column;
                    row[ConstraintCatalogColumn] = catalog;
                    row[ConstraintSchemaColumn] = InformationSchemaSchemaOf(table.Info.Name);
                    row[ConstraintNameColumn] = constraint.Name;
                    rows.Add(row);
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// <c>information_schema.check_constraints</c>: one row per CHECK constraint, with the expression the engine
    /// evaluates.
    /// </summary>
    private List<Dictionary<string, object>> BuildInformationSchemaCheckConstraintsRows(string catalog)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var table in ReadConstraintCatalog().Material)
        {
            foreach (var constraint in table.Constraints)
            {
                if (constraint.Kind != ConstraintKind.Check || constraint.Expression is null)
                {
                    continue;
                }

                var row = NewInformationSchemaRow(InformationSchemaCheckConstraintsColumns);
                row[ConstraintCatalogColumn] = catalog;
                row[ConstraintSchemaColumn] = InformationSchemaSchemaOf(table.Info.Name);
                row[ConstraintNameColumn] = constraint.Name;
                row["check_clause"] = constraint.Expression;
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>The column's 1-based position in the referenced table's declared key, or null when unknown.</summary>
    private static int? ReferencedKeyPosition(ConstraintCatalog catalog, ConstraintDescriptor constraint, int keyIndex)
    {
        // A composite key pairs its columns by position: the column at keyIndex references ReferencedColumns[keyIndex].
        var referencedColumn = keyIndex < constraint.ReferencedColumns.Count
            ? constraint.ReferencedColumns[keyIndex]
            : constraint.ReferencedColumn;
        if (constraint.ReferencedTable is null || referencedColumn is null)
        {
            return null;
        }

        if (!catalog.ByName.TryGetValue(constraint.ReferencedTable, out var referenced))
        {
            return null;
        }

        for (int i = 0; i < referenced.PrimaryKeyColumns.Count; i++)
        {
            if (referenced.PrimaryKeyColumns[i].Equals(referencedColumn, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1;
            }
        }

        return null;
    }
}
