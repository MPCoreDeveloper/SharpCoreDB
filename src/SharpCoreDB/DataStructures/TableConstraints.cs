// <copyright file="TableConstraints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;

/// <summary>Constraint kinds, in the SQL sense.</summary>
public enum ConstraintKind
{
    /// <summary>Primary key.</summary>
    PrimaryKey,

    /// <summary>Unique constraint.</summary>
    Unique,

    /// <summary>Foreign key.</summary>
    ForeignKey,

    /// <summary>Check constraint.</summary>
    Check,

    /// <summary>NOT NULL.</summary>
    NotNull,
}

/// <summary>
/// One constraint of a table, with its columns and — for a check or a foreign key — its expression/target.
/// <para>
/// <see cref="Name"/> is a deterministic identifier, not a declared name: SQLite and this engine keep no name for an
/// unnamed constraint, so a client can key on it without a name ever colliding. The format is
/// <c>PRIMARY_KEY:&lt;table&gt;</c>, <c>UNIQUE:&lt;table&gt;:&lt;c1,c2&gt;</c>, <c>NOT_NULL:&lt;table&gt;:&lt;col&gt;</c>,
/// <c>CHECK:&lt;table&gt;:&lt;n|col&gt;</c> and <c>FOREIGN_KEY:&lt;table&gt;:&lt;col&gt;:&lt;referenced table&gt;</c>.
/// </para>
/// </summary>
/// <param name="Name">Deterministic constraint identifier.</param>
/// <param name="Kind">Constraint kind.</param>
/// <param name="Columns">Columns the constraint covers, in declaration order.</param>
/// <param name="Expression">CHECK expression, when the kind carries one.</param>
/// <param name="ReferencedTable">Foreign key: the referenced table.</param>
/// <param name="ReferencedColumn">Foreign key: the referenced column.</param>
/// <param name="ReferencedConstraint">Foreign key: the referenced key's constraint name, when that table declares one.</param>
/// <param name="OnUpdate">Foreign key: the ON UPDATE action, in SQL spelling.</param>
/// <param name="OnDelete">Foreign key: the ON DELETE action, in SQL spelling.</param>
public sealed record ConstraintDescriptor(
    string Name,
    ConstraintKind Kind,
    IReadOnlyList<string> Columns,
    string? Expression = null,
    string? ReferencedTable = null,
    string? ReferencedColumn = null,
    string? ReferencedConstraint = null,
    string OnUpdate = "NO ACTION",
    string OnDelete = "NO ACTION")
{
    /// <summary>
    /// Foreign key: every referenced column, paired by position with <see cref="Columns"/>. For a key of one column it
    /// holds <see cref="ReferencedColumn"/> alone; it is empty for the other constraint kinds.
    /// </summary>
    public IReadOnlyList<string> ReferencedColumns { get; init; } =
        ReferencedColumn is null ? [] : [ReferencedColumn];

    /// <summary>The SQL spelling of <see cref="Kind"/> (<c>PRIMARY KEY</c>, <c>NOT NULL</c>, …).</summary>
    public string SqlName => Kind switch
    {
        ConstraintKind.PrimaryKey => "PRIMARY KEY",
        ConstraintKind.Unique => "UNIQUE",
        ConstraintKind.ForeignKey => "FOREIGN KEY",
        ConstraintKind.Check => "CHECK",
        _ => "NOT NULL",
    };
}

/// <summary>
/// Reads a table's constraints from the engine's own model — the primary key (<see cref="TableInfo.PrimaryKeyColumns"/>),
/// the unique constraints, per-column NOT NULL, table- and column-level CHECK expressions, and the foreign keys.
/// <para>
/// This is the single reader behind <c>information_schema.table_constraints</c> and its sibling views, the gRPC
/// <c>GetSchema</c> RPC and the REST <c>/schema</c> endpoint, and the binary (PostgreSQL-wire) catalog — so a client
/// cannot be told two different things about the same table depending on which protocol it speaks.
/// </para>
/// <para>
/// Nothing is inferred: a table without a declared key reports no PRIMARY KEY, and an unnamed constraint is named by
/// the deterministic scheme documented on <see cref="ConstraintDescriptor"/>.
/// </para>
/// </summary>
public static class TableConstraints
{
    /// <summary>Reads a table's constraints.</summary>
    /// <param name="info">The table metadata (its key and unique constraints).</param>
    /// <param name="columns">The table's client-facing columns, used for NOT NULL.</param>
    /// <param name="table">The live table, for CHECK and foreign-key details; <c>null</c> when unavailable.</param>
    /// <param name="catalog">The database's tables, so a foreign key can name the key it references; optional.</param>
    /// <returns>The constraints: primary key, unique, NOT NULL, check and foreign key, in that order.</returns>
    public static IReadOnlyList<ConstraintDescriptor> Read(
        TableInfo info,
        IReadOnlyList<ColumnInfo> columns,
        ITable? table = null,
        IReadOnlyList<TableInfo>? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(columns);

        var constraints = new List<ConstraintDescriptor>();

        // A table without a declared key carries the injected ULID `_rowid` as its storage key; that column is hidden
        // from the column list, so reporting it as a PRIMARY KEY would name a column a client cannot see. The stable
        // locator is reported instead through TableInfo.RowIdColumn.
        List<string> primaryKey = new(info.PrimaryKeyColumns.Count);
        foreach (var column in info.PrimaryKeyColumns)
        {
            if (info.RowIdColumn is null || !column.Equals(info.RowIdColumn, StringComparison.OrdinalIgnoreCase))
            {
                primaryKey.Add(column);
            }
        }

        if (primaryKey.Count > 0)
        {
            constraints.Add(new ConstraintDescriptor(
                $"PRIMARY_KEY:{info.Name}",
                ConstraintKind.PrimaryKey,
                primaryKey));
        }

        foreach (var unique in info.UniqueConstraints)
        {
            constraints.Add(new ConstraintDescriptor(
                $"UNIQUE:{info.Name}:{string.Join(",", unique)}",
                ConstraintKind.Unique,
                [.. unique]));
        }

        for (int i = 0; i < columns.Count; i++)
        {
            if (!columns[i].IsNullable)
            {
                constraints.Add(new ConstraintDescriptor(
                    $"NOT_NULL:{info.Name}:{columns[i].Name}",
                    ConstraintKind.NotNull,
                    [columns[i].Name]));
            }
        }

        if (table is null)
        {
            return constraints;
        }

        // Table-level CHECK constraints, as the expression kept between the parentheses. A declared name wins over the
        // deterministic CHECK:table:n scheme; an unnamed constraint keeps the scheme.
        IReadOnlyList<string?>? checkNames = TableConstraintAlterations.TryGetCheckNames(table);
        for (int i = 0; i < table.TableCheckConstraints.Count; i++)
        {
            var expression = table.TableCheckConstraints[i];
            if (string.IsNullOrWhiteSpace(expression))
            {
                continue;
            }

            var declaredName = checkNames is not null && i < checkNames.Count ? checkNames[i] : null;
            constraints.Add(new ConstraintDescriptor(
                string.IsNullOrWhiteSpace(declaredName) ? $"CHECK:{info.Name}:{i + 1}" : declaredName!,
                ConstraintKind.Check,
                [],
                expression));
        }

        // Column-level CHECK constraints, named by their column.
        for (int i = 0; i < table.ColumnCheckExpressions.Count && i < table.Columns.Count; i++)
        {
            var expression = table.ColumnCheckExpressions[i];
            if (string.IsNullOrWhiteSpace(expression))
            {
                continue;
            }

            constraints.Add(new ConstraintDescriptor(
                $"CHECK:{info.Name}:{table.Columns[i]}",
                ConstraintKind.Check,
                [table.Columns[i]],
                expression));
        }

        foreach (var foreignKey in table.ForeignKeys)
        {
            constraints.Add(new ConstraintDescriptor(
                $"FOREIGN_KEY:{info.Name}:{foreignKey.ColumnName}:{foreignKey.ReferencedTable}",
                ConstraintKind.ForeignKey,
                [.. foreignKey.KeyColumns],
                foreignKey.ReferencesPrimaryKey
                    ? $"REFERENCES \"{foreignKey.ReferencedTable}\""
                    : $"REFERENCES \"{foreignKey.ReferencedTable}\"(" +
                        string.Join(", ", foreignKey.ReferencedKeyColumns.Select(column => $"\"{column}\"")) + ")",
                foreignKey.ReferencedTable,
                foreignKey.ReferencedColumn,
                ResolvePrimaryKeyConstraintName(catalog, foreignKey.ReferencedTable),
                foreignKey.OnUpdate.ToString().ToUpperInvariant(),
                foreignKey.OnDelete.ToString().ToUpperInvariant())
            {
                ReferencedColumns = foreignKey.ReferencesPrimaryKey ? [] : [.. foreignKey.ReferencedKeyColumns],
            });
        }

        return constraints;
    }

    private static string? ResolvePrimaryKeyConstraintName(IReadOnlyList<TableInfo>? catalog, string referencedTable)
    {
        if (catalog is null)
        {
            return null;
        }

        foreach (var candidate in catalog)
        {
            if (candidate.Name.Equals(referencedTable, StringComparison.OrdinalIgnoreCase) &&
                candidate.PrimaryKeyColumns.Count > 0)
            {
                return $"PRIMARY_KEY:{candidate.Name}";
            }
        }

        return null;
    }
}
