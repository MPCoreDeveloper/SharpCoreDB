// <copyright file="DeclaredConstraintNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The names a <c>CREATE TABLE</c> declares for its PRIMARY KEY, UNIQUE and FOREIGN KEY constraints
/// (<c>CONSTRAINT uq_amount UNIQUE (amount)</c>) — issue #874: only a table CHECK kept its name, so the other kinds were
/// reported under the deterministic scheme and the round-trip DDL lost every name.
/// <para>
/// One implementation for both storage layouts. A table keeps a map from a table-independent constraint key
/// (<c>PRIMARY_KEY</c>, <c>UNIQUE:a,b</c>, <c>FOREIGN_KEY:a,b</c>) to the declared name; a constraint without an
/// entry keeps its deterministic name, so a table created before this change, or with unnamed constraints, reports
/// exactly what it reported before. Table-level CHECK names keep their own parallel list
/// (<see cref="TableConstraintAlterations"/>).
/// </para>
/// </summary>
internal static class DeclaredConstraintNames
{
    /// <summary>The key of a table's PRIMARY KEY.</summary>
    internal const string PrimaryKeyKey = "PRIMARY_KEY";

    /// <summary>
    /// The deterministic name an unnamed PRIMARY KEY constraint is reported by (spec 010, dialect-aware naming):
    /// the PostgreSQL and T-SQL profiles use PostgreSQL's <c>&lt;table&gt;_pkey</c>, the SQLite profiles keep the
    /// <c>PRIMARY_KEY:&lt;table&gt;</c> marker the engine always used.
    /// </summary>
    /// <param name="tableName">The table's name.</param>
    /// <param name="dialect">The table's active SQL dialect profile.</param>
    /// <returns>The deterministic constraint name.</returns>
    internal static string DefaultPrimaryKeyName(string tableName, SqlDialectKind dialect) =>
        dialect is SqlDialectKind.Postgres or SqlDialectKind.TSql ? $"{tableName}_pkey" : $"PRIMARY_KEY:{tableName}";

    /// <summary>
    /// Whether <paramref name="name"/> is the deterministic unnamed-PRIMARY-KEY name of <paramref name="tableName"/>
    /// under any dialect profile: the SQLite marker or PostgreSQL's <c>&lt;table&gt;_pkey</c>.
    /// </summary>
    /// <param name="name">The constraint name.</param>
    /// <param name="tableName">The table's name.</param>
    /// <returns><see langword="true"/> when the name denotes the table's unnamed PRIMARY KEY.</returns>
    internal static bool IsDefaultPrimaryKeyName(string name, string tableName) =>
        TryParseGenerated(name, out var kind, out _) && kind == DeclaredConstraintKind.PrimaryKey
        || name.Equals($"{tableName}_pkey", StringComparison.OrdinalIgnoreCase);

    /// <summary>The key of a UNIQUE constraint over <paramref name="columns"/>.</summary>
    /// <param name="columns">The key columns, in declaration order.</param>
    /// <returns>The key.</returns>
    internal static string UniqueKey(IEnumerable<string> columns) => "UNIQUE:" + string.Join(",", columns);

    /// <summary>The key of a FOREIGN KEY over <paramref name="columns"/>.</summary>
    /// <param name="columns">The child key columns, in declaration order.</param>
    /// <returns>The key.</returns>
    internal static string ForeignKeyKey(IEnumerable<string> columns) => "FOREIGN_KEY:" + string.Join(",", columns);

    /// <summary>
    /// Gets the live name map of a table that models declared names, or <see langword="null"/> for any other
    /// <see cref="ITable"/> implementation (a test fake).
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The map, keyed case-insensitively.</returns>
    internal static Dictionary<string, string>? TryGet(ITable? table) => table switch
    {
        Table concrete => concrete.DeclaredConstraintNames,
        SingleFileTable singleFile => singleFile.DeclaredConstraintNames,
        _ => null,
    };

    /// <summary>Gets the declared name of the constraint under <paramref name="key"/>, when one was declared.</summary>
    /// <param name="table">The table, or <see langword="null"/> when unavailable.</param>
    /// <param name="key">The constraint key.</param>
    /// <returns>The declared name, or <see langword="null"/>.</returns>
    internal static string? Find(ITable? table, string key) =>
        TryGet(table) is { } names && names.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    /// <summary>
    /// Records the names the table's stored <c>CREATE TABLE</c> text declares. Called once, when the table is created;
    /// the text is read by the same reader <c>sqlite_master</c> and <c>PRAGMA table_info</c> use, so both storage
    /// layouts agree on which constraint carries which name.
    /// </summary>
    /// <param name="table">The table just created, with its <see cref="ITable.CreateSql"/> set.</param>
    internal static void Capture(ITable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (TryGet(table) is not { } names)
        {
            return;
        }

        names.Clear();
        if (SqliteSchemaText.ParseTable(table.CreateSql) is not { } declared)
        {
            return;
        }

        foreach (var constraint in declared.Constraints)
        {
            if (string.IsNullOrWhiteSpace(constraint.Name))
            {
                continue;
            }

            var key = constraint.Kind switch
            {
                DeclaredConstraintKind.PrimaryKey => PrimaryKeyKey,
                DeclaredConstraintKind.Unique => UniqueKey(constraint.Columns),
                DeclaredConstraintKind.ForeignKey => ForeignKeyKey(constraint.Columns),
                _ => null, // a table CHECK keeps its name in its own list; a column CHECK has no named slot
            };

            if (key is not null)
            {
                names[key] = constraint.Name;
            }
        }
    }

    /// <summary>
    /// Keeps the map aligned with the table after <c>ALTER TABLE … RENAME COLUMN</c> or <c>DROP COLUMN</c>: a key that
    /// named the renamed column follows it when the table's constraint now names the new column, and a key whose
    /// constraint is gone is removed, so a later constraint over the same columns does not inherit a stale name.
    /// </summary>
    /// <param name="table">The altered table.</param>
    /// <param name="oldColumn">The column's name before a rename, or <see langword="null"/>.</param>
    /// <param name="newColumn">The column's name after a rename, or <see langword="null"/>.</param>
    internal static void Synchronize(ITable table, string? oldColumn = null, string? newColumn = null)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (TryGet(table) is not { Count: > 0 } names)
        {
            return;
        }

        foreach (var key in new List<string>(names.Keys))
        {
            if (Exists(table, key))
            {
                continue;
            }

            var renamed = oldColumn is null || newColumn is null ? null : RenameInKey(key, oldColumn, newColumn);
            if (renamed is not null && Exists(table, renamed))
            {
                names[renamed] = names[key];
            }

            names.Remove(key);
        }
    }

    /// <summary>
    /// Describes the declared constraint named <paramref name="name"/> that is not a CHECK, for the error
    /// <c>ALTER TABLE … DROP CONSTRAINT</c> gives when it cannot drop that kind.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="name">The constraint name.</param>
    /// <returns>The SQL kind (<c>UNIQUE</c>, <c>PRIMARY KEY</c>, <c>FOREIGN KEY</c>), or <see langword="null"/>.</returns>
    internal static string? FindKindByName(ITable table, string name)
    {
        if (TryGet(table) is not { } names)
        {
            return null;
        }

        foreach (var (key, declaredName) in names)
        {
            if (!declaredName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (key.Equals(PrimaryKeyKey, StringComparison.OrdinalIgnoreCase))
            {
                return "PRIMARY KEY";
            }

            return key.StartsWith("UNIQUE:", StringComparison.OrdinalIgnoreCase) ? "UNIQUE" : "FOREIGN KEY";
        }

        return null;
    }

    /// <summary>
    /// Reads a deterministic key-constraint name, as <see cref="TableConstraints"/> reports an unnamed constraint:
    /// <c>PRIMARY_KEY:&lt;table&gt;</c>, <c>UNIQUE:&lt;table&gt;:&lt;c1,c2&gt;</c> or
    /// <c>FOREIGN_KEY:&lt;table&gt;:&lt;first column&gt;:&lt;referenced table&gt;</c>.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="kind">The constraint kind.</param>
    /// <param name="columns">The key columns the name carries: every column of a UNIQUE, the first of a FOREIGN KEY,
    /// none for a PRIMARY KEY.</param>
    /// <returns><see langword="true"/> when the name follows the scheme.</returns>
    internal static bool TryParseGenerated(string name, out DeclaredConstraintKind kind, out List<string> columns)
    {
        kind = DeclaredConstraintKind.Check;
        columns = [];
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var parts = name.Split(':');
        if (parts[0].Equals(PrimaryKeyKey, StringComparison.OrdinalIgnoreCase) && parts.Length == 2)
        {
            kind = DeclaredConstraintKind.PrimaryKey;
            return true;
        }

        if (parts[0].Equals("UNIQUE", StringComparison.OrdinalIgnoreCase) && parts.Length == 3)
        {
            kind = DeclaredConstraintKind.Unique;
            columns = [.. parts[2].Split(',')];
            return true;
        }

        if (parts[0].Equals("FOREIGN_KEY", StringComparison.OrdinalIgnoreCase) && parts.Length == 4)
        {
            kind = DeclaredConstraintKind.ForeignKey;
            columns = [parts[2]];
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a key's columns match the columns a deterministic name carries (<see cref="TryParseGenerated"/>): any
    /// PRIMARY KEY, a UNIQUE over the same columns in the same order, a FOREIGN KEY whose first column is the one named.
    /// </summary>
    /// <param name="kind">The constraint kind.</param>
    /// <param name="keyColumns">The key's columns.</param>
    /// <param name="named">The columns the name carries.</param>
    /// <returns><see langword="true"/> when they match.</returns>
    internal static bool KeyMatches(DeclaredConstraintKind kind, IReadOnlyList<string> keyColumns, IReadOnlyList<string> named) => kind switch
    {
        DeclaredConstraintKind.PrimaryKey => true,
        DeclaredConstraintKind.Unique => keyColumns.SequenceEqual(named, StringComparer.OrdinalIgnoreCase),
        DeclaredConstraintKind.ForeignKey => keyColumns.Count > 0 && named.Count > 0 &&
            keyColumns[0].Equals(named[0], StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool Exists(ITable table, string key)
    {
        if (key.Equals(PrimaryKeyKey, StringComparison.OrdinalIgnoreCase))
        {
            return true; // a primary key cannot be dropped by ALTER TABLE in this engine
        }

        return table.UniqueConstraints.Any(unique => UniqueKey(unique).Equals(key, StringComparison.OrdinalIgnoreCase))
            || table.ForeignKeys.Any(foreignKey => ForeignKeyKey(foreignKey.KeyColumns).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private static string? RenameInKey(string key, string oldColumn, string newColumn)
    {
        int separator = key.IndexOf(':');
        if (separator < 0)
        {
            return null;
        }

        var columns = key[(separator + 1)..].Split(',');
        bool changed = false;
        for (int i = 0; i < columns.Length; i++)
        {
            if (columns[i].Equals(oldColumn, StringComparison.OrdinalIgnoreCase))
            {
                columns[i] = newColumn;
                changed = true;
            }
        }

        return changed ? key[..(separator + 1)] + string.Join(",", columns) : null;
    }
}
