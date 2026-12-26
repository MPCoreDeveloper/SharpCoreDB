// <copyright file="TableKeyAlterations.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// A key constraint read from <c>ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY …</c>.
/// </summary>
/// <param name="Name">The declared name, or <see langword="null"/> for an unnamed constraint.</param>
/// <param name="Kind">The constraint kind.</param>
/// <param name="Columns">The key columns, as written.</param>
/// <param name="ReferencedTable">Foreign key: the referenced table.</param>
/// <param name="ReferencedColumns">Foreign key: the referenced columns (empty for the referenced table's primary key).</param>
/// <param name="OnDelete">Foreign key: the ON DELETE action.</param>
/// <param name="OnUpdate">Foreign key: the ON UPDATE action.</param>
internal sealed record AddedKeyConstraint(
    string? Name,
    DeclaredConstraintKind Kind,
    List<string> Columns,
    string? ReferencedTable = null,
    List<string>? ReferencedColumns = null,
    FkAction OnDelete = FkAction.Restrict,
    FkAction OnUpdate = FkAction.Restrict);

/// <summary>
/// Applies <c>ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY …</c> and
/// <c>ALTER TABLE … DROP CONSTRAINT [IF EXISTS] name [CASCADE | RESTRICT]</c> for those kinds to a live table — one
/// implementation for both storage layouts, so the directory parser and the single-file parser cannot disagree about
/// what is validated, enforced, named or refused (issue #874 follow-up).
/// <para>
/// SQLite has none of these statements, so PostgreSQL is the reference: an added constraint validates the stored rows
/// first and is refused with PostgreSQL's message when a row violates it; once added it is enforced exactly as the same
/// constraint declared by <c>CREATE TABLE</c> (the UNIQUE list and its automatic index, the table's storage key, the
/// foreign-key list); and a PRIMARY KEY or UNIQUE that a foreign key references cannot be dropped without
/// <c>CASCADE</c>, which drops the referencing keys too. A constraint is found by its declared name or by the
/// deterministic name an unnamed one is reported under (<see cref="ConstraintDescriptor"/>).
/// </para>
/// </summary>
internal static class TableKeyAlterations
{
    private const string UniqueWord = "UNIQUE";

    private static readonly Regex ReferentialActionRegex = new(
        @"ON\s+(DELETE|UPDATE)\s+(CASCADE|RESTRICT|SET\s+NULL|NO\s+ACTION)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads the text after <c>ALTER TABLE t ADD</c> as a key constraint: <c>[CONSTRAINT name] UNIQUE (cols)</c>,
    /// <c>[CONSTRAINT name] PRIMARY KEY (cols)</c> or <c>[CONSTRAINT name] FOREIGN KEY (cols) REFERENCES p [(cols)]
    /// [ON DELETE action] [ON UPDATE action]</c>.
    /// </summary>
    /// <param name="definition">The text after <c>ADD</c>.</param>
    /// <param name="constraint">The constraint read.</param>
    /// <returns><see langword="true"/> when the text is one of those constraints.</returns>
    internal static bool TryRead(string definition, out AddedKeyConstraint? constraint)
    {
        constraint = null;
        var text = definition.AsSpan();
        int cursor = 0;
        string? name = null;
        if (TrySkipWord(text, cursor, "CONSTRAINT", out int afterConstraint))
        {
            if (!SqlIdentifierScanner.TryReadIdentifier(text, afterConstraint, out int nameStart, out int nameEnd))
            {
                return false;
            }

            name = SqlIdentifierScanner.IdentifierText(text[nameStart..nameEnd]);
            cursor = nameEnd;
        }

        // Issue #939: `PRIMARY KEY CLUSTERED (…) WITH (…) ON [PRIMARY]` and `UNIQUE NONCLUSTERED (… ASC)` — the layout
        // keyword, the per-column sort direction and the storage clauses are not modelled, so the canonical form is
        // what the readers below see (the same reduction CREATE TABLE applies).
        var rest = definition[cursor..];
        var normalized = TableConstraintClause.Normalize(rest);
        if (!ReferenceEquals(normalized, rest))
        {
            definition = definition[..cursor] + normalized;
            text = definition.AsSpan();
        }

        if (TrySkipWord(text, cursor, UniqueWord, out int afterUnique))
        {
            return TryReadKeyList(text, afterUnique, name, DeclaredConstraintKind.Unique, out constraint);
        }

        if (TrySkipWord(text, cursor, "PRIMARY", out int afterPrimary) && TrySkipWord(text, afterPrimary, "KEY", out int afterKey))
        {
            return TryReadKeyList(text, afterKey, name, DeclaredConstraintKind.PrimaryKey, out constraint);
        }

        return TrySkipWord(text, cursor, "FOREIGN", out _) && TryReadForeignKey(definition[cursor..], name, out constraint);
    }

    /// <summary>
    /// Adds a key constraint to a live table after validating the rows it already holds.
    /// </summary>
    /// <param name="tables">All tables of the database (a foreign key's referenced table is one of them).</param>
    /// <param name="table">The altered table.</param>
    /// <param name="tableName">The catalog name of the altered table.</param>
    /// <param name="constraint">The constraint to add.</param>
    /// <exception cref="InvalidOperationException">The constraint cannot be added; nothing was changed.</exception>
    internal static void Add(Dictionary<string, ITable> tables, ITable table, string tableName, AddedKeyConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(constraint);

        EnsureNameIsFree(table, tableName, constraint.Name);
        var columns = ResolveColumns(table, tableName, constraint.Columns, constraint.Kind);
        switch (constraint.Kind)
        {
            case DeclaredConstraintKind.Unique:
                AddUnique(table, tableName, constraint.Name, columns);
                break;
            case DeclaredConstraintKind.PrimaryKey:
                AddPrimaryKey(table, tableName, constraint.Name, columns);
                break;
            default:
                AddForeignKey(tables, table, tableName, constraint, columns);
                break;
        }
    }

    /// <summary>
    /// Drops a constraint by its declared or deterministic name: a UNIQUE, PRIMARY KEY or FOREIGN KEY here, anything else
    /// (a table CHECK) through <see cref="TableConstraintAlterations.DropConstraint"/>.
    /// </summary>
    /// <param name="tables">All tables of the database, for the keys that reference the dropped one.</param>
    /// <param name="table">The altered table.</param>
    /// <param name="tableName">The catalog name of the altered table.</param>
    /// <param name="name">The constraint name.</param>
    /// <param name="ifExists">Whether an unknown name is a no-op.</param>
    /// <param name="cascade">Whether foreign keys that reference a dropped key are dropped with it.</param>
    /// <returns>The other tables whose foreign keys <c>CASCADE</c> dropped, so the caller can persist them.</returns>
    /// <exception cref="InvalidOperationException">The constraint does not exist, or other keys depend on it.</exception>
    internal static IReadOnlyList<ITable> DropConstraint(
        Dictionary<string, ITable> tables, ITable table, string tableName, string name, bool ifExists, bool cascade)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var target = FindKey(table, tableName, name);
        if (target is null)
        {
            TableConstraintAlterations.DropConstraint(table, tableName, name, ifExists);
            return [];
        }

        List<Dependent> dependents = target.Kind == DeclaredConstraintKind.ForeignKey ? [] : FindDependents(tables, table, target);
        if (dependents.Count > 0 && !cascade)
        {
            var first = dependents[0];
            throw new InvalidOperationException(
                $"cannot drop constraint {name} on table {tableName} because other objects depend on it: constraint " +
                $"{first.ConstraintName} on table {first.TableName} depends on it. Use ALTER TABLE ... DROP CONSTRAINT ... " +
                "CASCADE to drop the dependent objects too.");
        }

        var changed = new List<ITable>();
        foreach (var dependent in dependents)
        {
            DropForeignKey(dependent.Table, dependent.ForeignKey);
            dependent.Table.CreateSql = SqliteSchemaText.ApplyAlter(
                dependent.Table.CreateSql,
                $"ALTER TABLE {SqliteSchemaText.Quote(dependent.TableName)} DROP CONSTRAINT {SqliteSchemaText.Quote(dependent.ConstraintName)}");
            if (!ReferenceEquals(dependent.Table, table) && !changed.Contains(dependent.Table))
            {
                changed.Add(dependent.Table);
            }
        }

        switch (target.Kind)
        {
            case DeclaredConstraintKind.Unique:
                table.UniqueConstraints.Remove(target.Unique!);
                AfterUniqueChange(table, dropped: true);
                SetName(table, DeclaredConstraintNames.UniqueKey(target.Columns), null);
                break;
            case DeclaredConstraintKind.PrimaryKey:
                DropPrimaryKey(table, target);
                SetName(table, DeclaredConstraintNames.PrimaryKeyKey, null);
                break;
            default:
                DropForeignKey(table, target.ForeignKey!);
                break;
        }

        return changed;
    }

    /// <summary>
    /// The columns of a table's declared primary key: the key columns of a keyed table, or — on directory storage, which
    /// keeps a composite key as a UNIQUE over its columns beside the row id — the UNIQUE the recorded <c>CREATE TABLE</c>
    /// text declares as the PRIMARY KEY. Empty for a table without a declared key.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The key columns, in key order.</returns>
    internal static List<string> PrimaryKeyColumns(ITable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (!table.HasInternalRowId)
        {
            var ordinals = table.PrimaryKeyOrdinals;
            if (ordinals.Count > 0)
            {
                return [.. ordinals.Where(ordinal => ordinal >= 0 && ordinal < table.Columns.Count).Select(ordinal => table.Columns[ordinal])];
            }
        }

        if (CompositeKeyUniqueIndex(table) is int composite and >= 0)
        {
            return [.. table.UniqueConstraints[composite]];
        }

        return [];
    }

    /// <summary>
    /// The position in <see cref="ITable.UniqueConstraints"/> of the UNIQUE that holds a directory table's composite
    /// primary key — the one the recorded <c>CREATE TABLE</c> text declares as the PRIMARY KEY — or <c>-1</c>. The last
    /// matching entry is the key's: CREATE TABLE and ADD PRIMARY KEY both append it after any UNIQUE declared over the
    /// same columns.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <returns>The index, or <c>-1</c> when the table keeps no composite key that way.</returns>
    internal static int CompositeKeyUniqueIndex(ITable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        // The text is only read for a directory table that has a multi-column UNIQUE at all.
        if (table is not Table || !table.UniqueConstraints.Exists(static unique => unique.Count > 1) ||
            SqliteSchemaText.ParseTable(table.CreateSql) is not { PrimaryKey.Count: > 1 } declared)
        {
            return -1;
        }

        return table.UniqueConstraints.FindLastIndex(unique => SameColumnSet(unique, declared.PrimaryKey));
    }

    private static void AddUnique(ITable table, string tableName, string? name, List<string> columns)
    {
        if (table.UniqueConstraints.Exists(unique => unique.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"a UNIQUE constraint over ({string.Join(", ", columns)}) already exists on table \"{tableName}\"");
        }

        EnsureUniqueRows(table, tableName, columns, name ?? $"UNIQUE:{tableName}:{string.Join(",", columns)}", requireNotNull: false);
        table.UniqueConstraints.Add(columns);
        AfterUniqueChange(table, dropped: false);
        SetName(table, DeclaredConstraintNames.UniqueKey(columns), name);
    }

    private static void AddPrimaryKey(ITable table, string tableName, string? name, List<string> columns)
    {
        if (PrimaryKeyColumns(table).Count > 0)
        {
            throw new InvalidOperationException($"multiple primary keys for table \"{tableName}\" are not allowed");
        }

        EnsureUniqueRows(table, tableName, columns, name ?? DeclaredConstraintNames.DefaultPrimaryKeyName(tableName, table.SqlDialect), requireNotNull: true);
        switch (table)
        {
            case Table directory when columns.Count == 1:
                directory.PromoteToPrimaryKey(columns[0]);
                directory.EnsureUniqueConstraintIndexes();
                break;
            case Table directory:
                // Directory storage keeps a composite key as CREATE TABLE … PRIMARY KEY (a, b) does: a UNIQUE over its
                // columns, with the row id staying the storage key.
                foreach (var column in columns)
                {
                    directory.IsNotNull[directory.Columns.IndexOf(column)] = true;
                }

                directory.UniqueConstraints.Add(columns);
                directory.EnsureUniqueConstraintIndexes();
                break;
            case SingleFileTable singleFile:
                singleFile.PromoteToPrimaryKey(columns);
                break;
            default:
                throw new InvalidOperationException($"Table '{tableName}' does not support ALTER TABLE ... ADD PRIMARY KEY.");
        }

        SetName(table, DeclaredConstraintNames.PrimaryKeyKey, name);
    }

    private static void AddForeignKey(
        Dictionary<string, ITable> tables, ITable table, string tableName, AddedKeyConstraint constraint, List<string> columns)
    {
        var parentName = constraint.ReferencedTable!;
        var parent = SqlForeignKeyEnforcement.FindTable(tables, parentName)
            ?? throw new InvalidOperationException($"relation \"{parentName}\" does not exist");

        var foreignKey = new ForeignKeyConstraint
        {
            ReferencedTable = parentName,
            OnDelete = constraint.OnDelete,
            OnUpdate = constraint.OnUpdate,
        };

        if (constraint.ReferencedColumns is not { Count: > 0 } named)
        {
            // REFERENCES p: the referenced table's primary key, as PostgreSQL resolves it. A keyed table's key is
            // referenced as CREATE TABLE … REFERENCES p stores it (resolved when checked); a directory composite key
            // has no key ordinals to resolve against, so its columns are written out.
            var primaryKey = PrimaryKeyColumns(parent);
            if (primaryKey.Count == 0)
            {
                throw new InvalidOperationException($"there is no primary key for referenced table \"{parentName}\"");
            }

            EnsureSameCount(columns, primaryKey);
            if (!parent.HasInternalRowId && parent.PrimaryKeyOrdinals.Count == primaryKey.Count)
            {
                foreignKey.SetColumnsReferencingPrimaryKey(columns);
            }
            else
            {
                foreignKey.SetColumns(columns, primaryKey);
            }
        }
        else
        {
            var referenced = ResolveColumns(parent, parentName, named, DeclaredConstraintKind.ForeignKey);
            EnsureSameCount(columns, referenced);
            if (!IsUniqueKey(parent, referenced))
            {
                throw new InvalidOperationException(
                    $"there is no unique constraint matching given keys for referenced table \"{parentName}\"");
            }

            foreignKey.SetColumns(columns, referenced);
        }

        if (table.ForeignKeys.Exists(existing => existing.KeyColumns.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"a FOREIGN KEY over ({string.Join(", ", columns)}) already exists on table \"{tableName}\"");
        }

        SqlForeignKeyEnforcement.ValidateExistingRows(
            tables, table, tableName, foreignKey, constraint.Name ?? GeneratedForeignKeyName(tableName, foreignKey));
        table.ForeignKeys.Add(foreignKey);
        SetName(table, DeclaredConstraintNames.ForeignKeyKey(columns), constraint.Name);
    }

    private static void DropPrimaryKey(ITable table, KeyTarget target)
    {
        switch (table)
        {
            case Table { HasInternalRowId: false, PrimaryKeyIndex: >= 0 } directory:
                directory.DemoteToRowIdKey();
                directory.EnsureUniqueConstraintIndexes(); // a UNIQUE on the former key column now needs its own index
                break;
            case Table directory:
                directory.UniqueConstraints.RemoveAll(unique => SameColumnSet(unique, target.Columns));
                directory.ResetUniqueConstraintIndexes();
                break;
            case SingleFileTable singleFile:
                singleFile.DemoteToRowIdKey();
                break;
            default:
                throw new InvalidOperationException($"Table '{table.Name}' does not support dropping its primary key.");
        }
    }

    private static void DropForeignKey(ITable table, ForeignKeyConstraint foreignKey)
    {
        table.ForeignKeys.Remove(foreignKey);
        SetName(table, DeclaredConstraintNames.ForeignKeyKey(foreignKey.KeyColumns), null);
    }

    /// <summary>Finds the key constraint <paramref name="name"/> denotes: a declared name first, then a deterministic one.</summary>
    private static KeyTarget? FindKey(ITable table, string tableName, string name)
    {
        var names = DeclaredConstraintNames.TryGet(table);
        string? DeclaredFor(string key) => names is not null && names.TryGetValue(key, out var declared) ? declared : null;
        bool Matches(string key, string generated) =>
            DeclaredFor(key) is { } declared
                ? declared.Equals(name, StringComparison.OrdinalIgnoreCase)
                : generated.Equals(name, StringComparison.OrdinalIgnoreCase);

        var primaryKey = PrimaryKeyColumns(table);
        if (primaryKey.Count > 0 && Matches(DeclaredConstraintNames.PrimaryKeyKey, DeclaredConstraintNames.DefaultPrimaryKeyName(tableName, table.SqlDialect)))
        {
            return new KeyTarget(DeclaredConstraintKind.PrimaryKey, primaryKey, null, null);
        }

        var unique = table.UniqueConstraints.FirstOrDefault(
            u => Matches(DeclaredConstraintNames.UniqueKey(u), $"UNIQUE:{tableName}:{string.Join(",", u)}"));
        if (unique is not null)
        {
            return new KeyTarget(DeclaredConstraintKind.Unique, unique, unique, null);
        }

        var foreignKey = table.ForeignKeys.FirstOrDefault(
            fk => Matches(DeclaredConstraintNames.ForeignKeyKey(fk.KeyColumns), GeneratedForeignKeyName(tableName, fk)));
        return foreignKey is null
            ? null
            : new KeyTarget(DeclaredConstraintKind.ForeignKey, [.. foreignKey.KeyColumns], null, foreignKey);
    }

    /// <summary>
    /// The foreign keys (in any table, this one included) that reference the dropped PRIMARY KEY or UNIQUE: a key
    /// written as <c>REFERENCES p</c> depends on the primary key; a key that names its columns depends on the dropped
    /// key when it references exactly those columns and no other key of the table covers them.
    /// </summary>
    private static List<Dependent> FindDependents(Dictionary<string, ITable> tables, ITable table, KeyTarget target)
    {
        var dependents = new List<Dependent>();
        foreach (var (childName, child) in tables)
        {
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (!ReferenceEquals(SqlForeignKeyEnforcement.FindTable(tables, foreignKey.ReferencedTable), table) ||
                    !DependsOn(child, table, foreignKey, target))
                {
                    continue;
                }

                var declared = DeclaredConstraintNames.Find(child, DeclaredConstraintNames.ForeignKeyKey(foreignKey.KeyColumns));
                dependents.Add(new Dependent(child, childName, foreignKey, declared ?? GeneratedForeignKeyName(childName, foreignKey)));
            }
        }

        return dependents;
    }

    private static bool DependsOn(ITable child, ITable parent, ForeignKeyConstraint foreignKey, KeyTarget target)
    {
        if (foreignKey.ReferencesPrimaryKey)
        {
            return target.Kind == DeclaredConstraintKind.PrimaryKey;
        }

        var referenced = SqlForeignKeyEnforcement.TryResolveReferencedColumns(child, parent, foreignKey);
        if (!SameColumnSet(referenced, target.Columns))
        {
            return false;
        }

        // Another key over the same columns still backs the reference.
        bool coveredByPrimaryKey = target.Kind != DeclaredConstraintKind.PrimaryKey && SameColumnSet(PrimaryKeyColumns(parent), referenced);
        int uniquesOverColumns = parent.UniqueConstraints.Count(unique => SameColumnSet(unique, referenced));
        int remainingUniques = target.Kind == DeclaredConstraintKind.Unique ? uniquesOverColumns - 1 : uniquesOverColumns;
        return !coveredByPrimaryKey && remainingUniques <= 0;
    }

    private static bool IsUniqueKey(ITable table, IReadOnlyList<string> columns) =>
        SameColumnSet(PrimaryKeyColumns(table), columns) ||
        table.UniqueConstraints.Exists(unique => SameColumnSet(unique, columns)) ||
        table.RegisteredIndexDefinitions.Any(index => index.IsUnique && index.Columns is { } indexed && SameColumnSet(indexed, columns));

    /// <summary>
    /// Refuses a key the stored rows already violate, with PostgreSQL's messages: a duplicate key (NULLs are distinct,
    /// so a key with a NULL never conflicts) or — for a primary key — a NULL in a key column.
    /// </summary>
    private static void EnsureUniqueRows(ITable table, string tableName, List<string> columns, string constraintName, bool requireNotNull)
    {
        var ordinals = columns.ConvertAll(column => table.Columns.IndexOf(column));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in table.Select(null, null, true, false))
        {
            var values = columns.ConvertAll(column => row.TryGetValue(column, out var value) ? value : null);
            int nullAt = values.FindIndex(static value => value is null or DBNull);
            if (nullAt >= 0)
            {
                if (requireNotNull)
                {
                    throw new InvalidOperationException($"column \"{columns[nullAt]}\" of relation \"{tableName}\" contains null values");
                }

                continue;
            }

            if (!seen.Add(CanonicalKey(table, ordinals, values)))
            {
                throw new InvalidOperationException(
                    $"could not create unique index \"{constraintName}\": Key ({string.Join(", ", columns)})=" +
                    $"({string.Join(", ", values.ConvertAll(static value => Convert.ToString(value, CultureInfo.InvariantCulture)))}) is duplicated.");
            }
        }
    }

    /// <summary>A key's comparable form under each column's collation, length-prefixed so the parts stay distinct.</summary>
    private static string CanonicalKey(ITable table, List<int> ordinals, List<object?> values)
    {
        var key = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            var text = values[i] as string ?? Convert.ToString(values[i], CultureInfo.InvariantCulture) ?? string.Empty;
            var collation = ordinals[i] >= 0 && ordinals[i] < table.ColumnCollations.Count
                ? table.ColumnCollations[ordinals[i]]
                : CollationType.Binary;
            text = collation switch
            {
                CollationType.NoCase or CollationType.UnicodeCaseInsensitive => text.ToUpperInvariant(),
                CollationType.RTrim => text.TrimEnd(),
                _ => text,
            };
            key.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
        }

        return key.ToString();
    }

    private static void AfterUniqueChange(ITable table, bool dropped)
    {
        switch (table)
        {
            case Table directory when dropped:
                directory.ResetUniqueConstraintIndexes();
                break;
            case Table directory:
                directory.EnsureUniqueConstraintIndexes();
                break;
            case SingleFileTable singleFile:
                singleFile.InvalidateUniqueKeySets();
                break;
        }
    }

    /// <summary>Resolves key columns to the table's own spelling, refusing an unknown, hidden or repeated column.</summary>
    private static List<string> ResolveColumns(ITable table, string tableName, List<string> names, DeclaredConstraintKind kind)
    {
        var resolved = new List<string>(names.Count);
        foreach (var name in names)
        {
            var column = table.Columns.Find(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (column is null || SharpCoreDB.Constants.PersistenceConstants.IsVirtualRowIdColumnName(column) ||
                (table.HasInternalRowId && column.Equals(SharpCoreDB.Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(kind == DeclaredConstraintKind.ForeignKey
                    ? $"column \"{name}\" referenced in foreign key constraint does not exist"
                    : $"column \"{name}\" named in key does not exist");
            }

            if (resolved.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"column \"{column}\" appears twice in a key of table \"{tableName}\"");
            }

            resolved.Add(column);
        }

        return resolved;
    }

    /// <summary>Refuses a declared name another constraint of the table already carries.</summary>
    private static void EnsureNameIsFree(ITable table, string tableName, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        bool taken = (DeclaredConstraintNames.TryGet(table)?.Values.Any(existing => existing.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? false) ||
            (TableConstraintAlterations.TryGetCheckNames(table)?.Exists(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)) ?? false);
        if (taken)
        {
            throw new InvalidOperationException($"constraint \"{name}\" for relation \"{tableName}\" already exists");
        }
    }

    private static void EnsureSameCount(List<string> columns, IReadOnlyList<string> referenced)
    {
        if (columns.Count != referenced.Count)
        {
            throw new InvalidOperationException(SqlForeignKeyClause.ColumnCountMismatch);
        }
    }

    private static void SetName(ITable table, string key, string? name)
    {
        if (DeclaredConstraintNames.TryGet(table) is not { } names)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            names.Remove(key);
        }
        else
        {
            names[key] = name;
        }
    }

    private static string GeneratedForeignKeyName(string tableName, ForeignKeyConstraint foreignKey) =>
        $"FOREIGN_KEY:{tableName}:{foreignKey.ColumnName}:{foreignKey.ReferencedTable}";

    private static bool SameColumnSet(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Count > 0 && left.Count == right.Count &&
        left.All(column => right.Contains(column, StringComparer.OrdinalIgnoreCase));

    private static bool TryReadKeyList(
        ReadOnlySpan<char> text, int index, string? name, DeclaredConstraintKind kind, out AddedKeyConstraint? constraint)
    {
        constraint = null;
        if (!SqlForeignKeyClause.TryReadColumnList(text, index, out var columns, out int end) || !IsStatementEnd(text, end))
        {
            return false;
        }

        constraint = new AddedKeyConstraint(name, kind, columns);
        return true;
    }

    private static bool TryReadForeignKey(string definition, string? name, out AddedKeyConstraint? constraint)
    {
        constraint = null;
        if (!SqlForeignKeyClause.TryReadTableConstraint(
                definition, out var columns, out var referencedTable, out var referencedColumns, out int end))
        {
            return false;
        }

        var onDelete = FkAction.Restrict;
        var onUpdate = FkAction.Restrict;
        foreach (var groups in ReferentialActionRegex.Matches(definition[end..]).Select(static match => match.Groups))
        {
            var action = string.Join(' ', groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant() switch
            {
                "CASCADE" => FkAction.Cascade,
                "SET NULL" => FkAction.SetNull,
                "NO ACTION" => FkAction.NoAction,
                _ => FkAction.Restrict,
            };

            if (groups[1].Value.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                onDelete = action;
            }
            else
            {
                onUpdate = action;
            }
        }

        constraint = new AddedKeyConstraint(name, DeclaredConstraintKind.ForeignKey, columns, referencedTable, referencedColumns, onDelete, onUpdate);
        return true;
    }

    /// <summary>Whether only whitespace and an optional semicolon follow <paramref name="index"/>.</summary>
    private static bool IsStatementEnd(ReadOnlySpan<char> text, int index) =>
        text[index..].Trim().TrimEnd(';').Trim().IsEmpty;

    /// <summary>Skips <paramref name="word"/> when it is the next token, whatever punctuation follows it.</summary>
    private static bool TrySkipWord(ReadOnlySpan<char> text, int index, string word, out int next)
    {
        next = 0;
        int start = SqlIdentifierScanner.SkipWhitespace(text, index);
        int after = start + word.Length;
        if (after > text.Length || !text.Slice(start, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase) ||
            (after < text.Length && (char.IsLetterOrDigit(text[after]) || text[after] is '_' or '$')))
        {
            return false;
        }

        next = after;
        return true;
    }

    /// <summary>The key constraint a DROP CONSTRAINT names.</summary>
    private sealed record KeyTarget(
        DeclaredConstraintKind Kind,
        IReadOnlyList<string> Columns,
        List<string>? Unique,
        ForeignKeyConstraint? ForeignKey);

    /// <summary>A foreign key that references a dropped key.</summary>
    private sealed record Dependent(ITable Table, string TableName, ForeignKeyConstraint ForeignKey, string ConstraintName);
}
