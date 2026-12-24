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
/// <see cref="Name"/> is the name the DDL declared (<c>CONSTRAINT uq_amount UNIQUE (amount)</c>) for a PRIMARY KEY,
/// UNIQUE, FOREIGN KEY or table-level CHECK constraint, and <see cref="IsDeclaredName"/> is then <see langword="true"/>
/// (issue #874). An unnamed constraint keeps a deterministic identifier, so a client can key on it without a name ever
/// colliding: <c>PRIMARY_KEY:&lt;table&gt;</c>, <c>UNIQUE:&lt;table&gt;:&lt;c1,c2&gt;</c>,
/// <c>NOT_NULL:&lt;table&gt;:&lt;col&gt;</c>, <c>CHECK:&lt;table&gt;:&lt;n|col&gt;</c> and
/// <c>FOREIGN_KEY:&lt;table&gt;:&lt;col&gt;:&lt;referenced table&gt;</c>.
/// </para>
/// </summary>
/// <param name="Name">The declared constraint name, or the deterministic identifier of an unnamed constraint.</param>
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

    /// <summary>
    /// Gets a value indicating whether <see cref="Name"/> was declared by the DDL (<c>CONSTRAINT name …</c>) rather than
    /// derived by the deterministic scheme — the generated <c>CREATE TABLE</c> script writes a declared name back.
    /// </summary>
    public bool IsDeclaredName { get; init; }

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
/// Nothing is inferred: a table without a declared key reports no PRIMARY KEY, a declared constraint name is reported as
/// declared, and an unnamed constraint is named by the deterministic scheme documented on
/// <see cref="ConstraintDescriptor"/>.
/// </para>
/// </summary>
public static class TableConstraints
{
    /// <summary>Reads a table's constraints.</summary>
    /// <param name="info">The table metadata (its key and unique constraints).</param>
    /// <param name="columns">The table's client-facing columns, used for NOT NULL.</param>
    /// <param name="table">The live table, for CHECK and foreign-key details; <c>null</c> when unavailable.</param>
    /// <param name="catalog">The database's tables, so a foreign key can name the key it references; optional.</param>
    /// <param name="tableLookup">
    /// Resolves a live table by name, so a foreign key reports the declared name of the key it references; optional
    /// (without it the referenced key is named by the deterministic scheme).
    /// </param>
    /// <returns>The constraints: primary key, unique, NOT NULL, check and foreign key, in that order.</returns>
    public static IReadOnlyList<ConstraintDescriptor> Read(
        TableInfo info,
        IReadOnlyList<ColumnInfo> columns,
        ITable? table = null,
        IReadOnlyList<TableInfo>? catalog = null,
        Func<string, ITable?>? tableLookup = null)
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

        // A declared name (CONSTRAINT pk_t PRIMARY KEY …) wins over the deterministic scheme; an unnamed constraint keeps
        // the scheme, which other code keys on (issue #874).
        if (primaryKey.Count > 0)
        {
            var declaredPrimaryKey = DeclaredConstraintNames.Find(table, DeclaredConstraintNames.PrimaryKeyKey);
            constraints.Add(new ConstraintDescriptor(
                declaredPrimaryKey ?? DeclaredConstraintNames.DefaultPrimaryKeyName(
                    info.Name, table?.SqlDialect ?? SqlDialectKind.Native),
                ConstraintKind.PrimaryKey,
                primaryKey)
            {
                IsDeclaredName = declaredPrimaryKey is not null,
            });
        }

        foreach (var unique in info.UniqueConstraints)
        {
            var declaredUnique = DeclaredConstraintNames.Find(table, DeclaredConstraintNames.UniqueKey(unique));
            constraints.Add(new ConstraintDescriptor(
                declaredUnique ?? $"UNIQUE:{info.Name}:{string.Join(",", unique)}",
                ConstraintKind.Unique,
                [.. unique])
            {
                IsDeclaredName = declaredUnique is not null,
            });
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
            bool isDeclared = !string.IsNullOrWhiteSpace(declaredName);
            constraints.Add(new ConstraintDescriptor(
                isDeclared ? declaredName! : $"CHECK:{info.Name}:{i + 1}",
                ConstraintKind.Check,
                [],
                expression)
            {
                IsDeclaredName = isDeclared,
            });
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
            var declaredForeignKey = DeclaredConstraintNames.Find(table, DeclaredConstraintNames.ForeignKeyKey(foreignKey.KeyColumns));
            constraints.Add(new ConstraintDescriptor(
                declaredForeignKey ?? $"FOREIGN_KEY:{info.Name}:{foreignKey.ColumnName}:{foreignKey.ReferencedTable}",
                ConstraintKind.ForeignKey,
                [.. foreignKey.KeyColumns],
                foreignKey.ReferencesPrimaryKey
                    ? $"REFERENCES \"{foreignKey.ReferencedTable}\""
                    : $"REFERENCES \"{foreignKey.ReferencedTable}\"(" +
                        string.Join(", ", foreignKey.ReferencedKeyColumns.Select(column => $"\"{column}\"")) + ")",
                foreignKey.ReferencedTable,
                foreignKey.ReferencedColumn,
                ResolvePrimaryKeyConstraintName(catalog, foreignKey.ReferencedTable, tableLookup),
                foreignKey.OnUpdate.ToString().ToUpperInvariant(),
                foreignKey.OnDelete.ToString().ToUpperInvariant())
            {
                ReferencedColumns = foreignKey.ReferencesPrimaryKey ? [] : [.. foreignKey.ReferencedKeyColumns],
                IsDeclaredName = declaredForeignKey is not null,
            });
        }

        return constraints;
    }

    /// <summary>
    /// Reads a table's constraints without a live-table resolver — the public shape shipped in 2.3.15.
    /// Kept as an exact overload for binary compatibility (the API validation gate compares against the
    /// 2.3.15 package): callers compiled against that signature keep binding, and the lookup-less
    /// behavior is unchanged (a foreign key names the referenced key by the deterministic scheme).
    /// </summary>
    /// <param name="info">The table metadata (its key and unique constraints).</param>
    /// <param name="columns">The table's client-facing columns, used for NOT NULL.</param>
    /// <param name="table">The live table, for CHECK and foreign-key details; <c>null</c> when unavailable.</param>
    /// <param name="catalog">The database's tables, so a foreign key can name the key it references; optional.</param>
    /// <returns>The constraints: primary key, unique, NOT NULL, check and foreign key, in that order.</returns>
    public static IReadOnlyList<ConstraintDescriptor> Read(
        TableInfo info,
        IReadOnlyList<ColumnInfo> columns,
        ITable? table,
        IReadOnlyList<TableInfo>? catalog) =>
        Read(info, columns, table, catalog, tableLookup: null);

    private static string? ResolvePrimaryKeyConstraintName(
        IReadOnlyList<TableInfo>? catalog,
        string referencedTable,
        Func<string, ITable?>? tableLookup)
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
                // The referenced key under the name its own table reports it by, declared or deterministic.
                return DeclaredConstraintNames.Find(tableLookup?.Invoke(candidate.Name), DeclaredConstraintNames.PrimaryKeyKey)
                    ?? DeclaredConstraintNames.DefaultPrimaryKeyName(
                        candidate.Name, tableLookup?.Invoke(candidate.Name)?.SqlDialect ?? SqlDialectKind.Native);
            }
        }

        return null;
    }
}
