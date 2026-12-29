// <copyright file="Table.UniqueKeys.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Globalization;
using SharpCoreDB.Interfaces;

/// <summary>
/// Table partial — uniqueness of the PRIMARY KEY and of UNIQUE constraints (single- and multi-column) on every write path.
/// <para>
/// Up to 2.1.4 two guarantees were missing (known issues §8 and §9). An UPDATE that changed the primary key never
/// checked the new key: <c>UPDATE t SET id = 1 WHERE id = 3</c> with a row 1 present was accepted, the primary-key
/// index was re-pointed at the moved row and the original row 1 became unreachable. And a UNIQUE column constraint was
/// parsed and stored but never enforced — the INSERT-time check was a stub, a UNIQUE <em>index</em> was checked only on
/// a single-row INSERT into a columnar table, and multi-row INSERTs and UPDATEs were never checked.
/// </para>
/// <para>
/// A UNIQUE column now gets an automatic unique hash index, as SQLite gives it a <c>sqlite_autoindex_…</c>, so the
/// check is a hash lookup. A multi-column UNIQUE (a, b) — a composite PRIMARY KEY is one — gets a hash index on its
/// first column, which narrows the check to the rows sharing that value; up to 2.1.4 it was never checked at all. Every
/// check starts with a test that allocates nothing and returns at once for a table or a statement without keys to
/// protect, which keeps the measured write paths unchanged.
/// </para>
/// </summary>
public partial class Table
{
    /// <summary>
    /// Registers an automatic unique hash index for every single-column UNIQUE constraint that has none — at CREATE TABLE
    /// and on every open, so tables created before this existed are covered too. Registration does not build anything:
    /// the index is built from the stored rows on first use, and rows stored before (duplicates included) never make
    /// registration fail; only a new duplicate is refused.
    /// </summary>
    internal void EnsureUniqueConstraintIndexes()
    {
        for (int i = 0; i < this.UniqueConstraints.Count; i++)
        {
            var constraint = this.UniqueConstraints[i];
            var indexName = $"sqlite_autoindex_{this.Name}_{i + 1}";
            if (constraint.Count == 0 || this.indexNameToColumn.ContainsKey(indexName))
            {
                continue;
            }

            if (constraint.Count > 1)
            {
                // A multi-column constraint: a non-unique index on its first column finds the candidate rows.
                var columns = ResolveCompositeConstraint(constraint);
                if (columns is not null)
                {
                    CreateHashIndex(indexName, columns[0], isUnique: false);
                }

                continue;
            }

            var column = this.Columns.Find(c => c.Equals(constraint[0], StringComparison.OrdinalIgnoreCase));
            if (column is null || (this.PrimaryKeyIndex >= 0 && column == this.Columns[this.PrimaryKeyIndex]))
            {
                continue;
            }

            CreateHashIndex(indexName, column, isUnique: true);
        }
    }

    /// <summary>Returns <c>true</c> when any unique index (other than the primary key's) is registered. Allocates nothing.</summary>
    private bool HasUniqueIndex()
    {
        foreach (var (column, metadata) in
                 this.registeredIndexes) // NOSONAR:S3267 - write hot path: LINQ would allocate
        {
            if (metadata.IsUnique && !IsPrimaryKeyColumn(column))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="updates"/> sets the primary key or a uniquely indexed column. Allocates
    /// nothing, so every UPDATE path can ask it first.
    /// </summary>
    private bool UpdateTouchesKeyColumns(UpdateSet updates)
    {
        // Issue #936: a filtered UNIQUE index's predicate can bring a row into the constrained set (SET active = 1), so
        // any UPDATE on a table that has one goes through the full key-change validation. A table without one is
        // untouched by this check.
        if (this.filteredUniqueDefinitions.Count > 0)
        {
            return true;
        }

        if (this.PrimaryKeyIndex >= 0 && TryGetUpdateValue(updates, this.Columns[this.PrimaryKeyIndex], out _))
        {
            return true;
        }

        foreach (var (column, metadata) in
                 this.registeredIndexes) // NOSONAR:S3267 - write hot path: LINQ would allocate
        {
            if (metadata.IsUnique && !IsPrimaryKeyColumn(column) && TryGetUpdateValue(updates, column, out _))
            {
                return true;
            }
        }

        foreach (var constraint in this.UniqueConstraints) // NOSONAR:S3267 - write hot path: LINQ would allocate
        {
            if (constraint.Count < 2)
            {
                continue;
            }

            foreach (var column in constraint) // NOSONAR:S3267 - write hot path: LINQ would allocate
            {
                if (TryGetUpdateValue(updates, column, out _))
                {
                    return true;
                }
            }
        }

        // A composite UNIQUE index is the same check declared as an index (issue #910): its columns are as much key
        // columns of the row as a UNIQUE (a, b) constraint's are.
        foreach (var columns in this.compositeUniqueDefinitionColumns)
        {
            foreach (var column in columns)
            {
                if (TryGetUpdateValue(updates, column, out _))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when the table has a multi-column UNIQUE constraint or a composite UNIQUE index. Allocates
    /// nothing.
    /// </summary>
    private bool HasCompositeUniqueConstraint()
    {
        foreach (var constraint in this.UniqueConstraints) // NOSONAR:S3267 - write hot path: LINQ would allocate
        {
            if (constraint.Count > 1)
            {
                return true;
            }
        }

        return this.compositeUniqueDefinitionColumns.Count > 0;
    }

    // The three entry points below take the no-unique-index exit before anything is captured: a lambda that captures a
    // parameter makes the compiler allocate its closure at method entry, so the capturing calls live in the *Core
    // helpers and an INSERT into a table without unique indexes allocates nothing here.

    /// <summary>Validates one inserted row against the unique indexes. Returns at once without any.</summary>
    private void ValidateUniqueValues(Dictionary<string, object> row)
    {
        if (HasUniqueIndex() || HasCompositeUniqueConstraint() || this.filteredUniqueDefinitions.Count > 0)
        {
            ValidateUniqueValuesCore(row);
        }
    }

    /// <summary>Validates inserted rows (one statement) against the unique indexes and against each other.</summary>
    private void ValidateUniqueValues(IReadOnlyList<Dictionary<string, object>> rows)
    {
        if (HasUniqueIndex() || HasCompositeUniqueConstraint() || this.filteredUniqueDefinitions.Count > 0)
        {
            ValidateUniqueValuesCore(rows);
        }
    }

    /// <summary>Validates inserted rows in table column order (the batch parser's shape).</summary>
    private void ValidateUniqueValues(object[][] rows)
    {
        if (HasUniqueIndex() || HasCompositeUniqueConstraint() || this.filteredUniqueDefinitions.Count > 0)
        {
            ValidateUniqueValuesCore(rows);
        }
    }

    /// <summary>
    /// Builds the resolved key definitions from the table's unique indexes and constraints for the shared
    /// <see cref="UniqueKeyRules"/> enforcement path.
    /// </summary>
    private List<UniqueKeyRules.UniqueKeySpec> BuildUniqueKeySpecs()
    {
        var specs = new List<UniqueKeyRules.UniqueKeySpec>();
        foreach (var column in UniqueIndexedColumns())
        {
            specs.Add(CreateUniqueKeySpec([column], filter: null));
        }

        foreach (var constraint in CompositeUniqueConstraints())
        {
            specs.Add(CreateUniqueKeySpec(constraint, filter: null));
        }

        foreach (var definition in this.filteredUniqueDefinitions)
        {
            if (this.ResolveCompositeConstraint(definition.Columns) is { } columns)
            {
                specs.Add(CreateUniqueKeySpec(columns, definition.Filter));
            }
        }

        return specs;
    }

    private UniqueKeyRules.UniqueKeySpec CreateUniqueKeySpec(IReadOnlyList<string> columns, string? filter)
    {
        var collations = new CollationType[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            int ordinal = this.Columns.IndexOf(columns[i]);
            collations[i] = ordinal >= 0 && ordinal < this.ColumnCollations.Count
                ? this.ColumnCollations[ordinal]
                : CollationType.Binary;
        }

        return new UniqueKeyRules.UniqueKeySpec(columns, collations, filter);
    }

    private bool UniqueKeyExists(UniqueKeyRules.UniqueKeySpec spec, string _, Dictionary<string, object> row)
    {
        var columns = spec.Columns;
        var values = new Dictionary<string, object>(columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            values[column] = row.TryGetValue(column, out var value) ? value! : null!;
        }

        if (spec.Filter is not null)
        {
            return this.HasMatchingHolder([.. columns], values, spec.Filter);
        }

        if (columns.Count == 1)
        {
            var column = columns[0];
            this.EnsureIndexLoaded(column);
            if (this.hashIndexes.TryGetValue(column, out var hashIndex))
            {
                var value = values[column];
                return value is not null and not DBNull && HashIndexHoldsLiveRow(hashIndex, value);
            }
        }

        return this.FindCompositeKeyHolders([.. columns], values).Count > 0;
    }

    private void ThrowUniqueViolation(UniqueKeyRules.UniqueKeySpec spec, Dictionary<string, object> row)
    {
        if (spec.Filter is not null || spec.Columns.Count > 1)
        {
            var columns = new List<string>(spec.Columns);
            throw DuplicateCompositeValue(columns, KeyValues(columns, row));
        }

        var column = spec.Columns[0];
        var value = row.TryGetValue(column, out var current) ? current : null;
        throw DuplicateUniqueValue(column, value!);
    }

    private List<UniqueKeyRules.UniqueKeySpec> UniqueKeySpecs()
    {
        if (!HasUniqueIndex() && !HasCompositeUniqueConstraint() && this.filteredUniqueDefinitions.Count == 0)
        {
            return [];
        }

        return BuildUniqueKeySpecs();
    }

    private void ValidateUniqueValuesCoreForRow(Dictionary<string, object> row)
    {
        var specs = UniqueKeySpecs();
        if (specs.Count == 0)
        {
            return;
        }

        UniqueKeyRules.ValidateInsert(
            specs,
            row,
            (filter, candidate) => this.WhereEvaluator.Matches(candidate, filter),
            UniqueKeyExists,
            ThrowUniqueViolation);
    }

    private void ValidateUniqueValuesCoreForRows(IReadOnlyList<Dictionary<string, object>> rows)
    {
        var specs = UniqueKeySpecs();
        if (specs.Count == 0)
        {
            return;
        }

        UniqueKeyRules.ValidateInsertBatch(
            specs,
            rows,
            (filter, candidate) => this.WhereEvaluator.Matches(candidate, filter),
            UniqueKeyExists,
            ThrowUniqueViolation);
    }

    private void ValidateUniqueValuesCoreForRows(object[][] rows)
    {
        var specs = UniqueKeySpecs();
        if (specs.Count == 0)
        {
            return;
        }

        var materialized = new List<Dictionary<string, object>>(rows.Length);
        for (int r = 0; r < rows.Length; r++)
        {
            var row = new Dictionary<string, object>(this.Columns.Count, StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < this.Columns.Count; c++)
            {
                row[this.Columns[c]] = c < rows[r].Length ? rows[r][c] : null!;
            }

            materialized.Add(row);
        }

        UniqueKeyRules.ValidateInsertBatch(
            specs,
            materialized,
            (filter, candidate) => this.WhereEvaluator.Matches(candidate, filter),
            UniqueKeyExists,
            ThrowUniqueViolation);
    }

    /// <summary>
    /// Whether a stored row holds the key in <paramref name="values"/> <em>and</em> satisfies the index's predicate —
    /// the rows a filtered <c>UNIQUE</c> index actually covers (issue #936). The candidates come from the hash index on
    /// the key's first column, so a row the predicate excludes is never mistaken for a duplicate.
    /// </summary>
    /// <param name="columns">The index's key columns.</param>
    /// <param name="values">The key values, one per column.</param>
    /// <param name="filter">The index's predicate.</param>
    /// <returns><see langword="true"/> when a matching stored row holds the key.</returns>
    private bool HasMatchingHolder(List<string> columns, Dictionary<string, object> values, string filter)
    {
        foreach (var holder in this.FindCompositeKeyHolders(columns, values))
        {
            if (this.WhereEvaluator.Matches(holder, filter))
            {
                return true;
            }
        }

        return false;
    }

    private void ValidateUniqueValuesCore(Dictionary<string, object> row) =>
        ValidateUniqueValuesCoreForRow(row);

    private void ValidateUniqueValuesCore(IReadOnlyList<Dictionary<string, object>> rows) =>
        ValidateUniqueValuesCoreForRows(rows);

    private void ValidateUniqueValuesCore(object[][] rows) =>
        ValidateUniqueValuesCoreForRows(rows);

    /// <summary>
    /// Validates a statement's (or a batch's) key changes before any row is written: a primary key or a uniquely indexed
    /// column may only take a value no other row holds — counting the values earlier changes in the same batch claim and
    /// release — and a SET of such a column may match at most one row. An UPDATE that keeps a row's own value passes.
    /// </summary>
    /// <param name="changes">Each change's matched rows and SET values, in execution order.</param>
    private void ValidateKeyChanges(
        IReadOnlyList<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)> changes)
    {
        if (this.PrimaryKeyIndex >= 0)
        {
            var pkColumn = this.Columns[this.PrimaryKeyIndex];
            ValidateKeyColumnChanges(changes, pkColumn, value => UniqueKey(pkColumn, value), (key, _) => IsPrimaryKeyTaken(key),
                isPrimaryKey: true);
        }

        var specs = BuildUniqueKeySpecs();
        if (specs.Count == 0)
        {
            return;
        }

        var transitions = BuildUniqueKeyTransitions(changes);
        if (transitions.Count == 0)
        {
            return;
        }

        UniqueKeyRules.ValidateUpdate(
            specs,
            transitions,
            (filter, candidate) => this.WhereEvaluator.Matches(candidate, filter),
            UniqueKeyExists,
            ThrowUniqueViolation);
    }

    private List<UniqueKeyRules.UniqueKeyTransition> BuildUniqueKeyTransitions(
        IReadOnlyList<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)> changes)
    {
        var transitions = new List<UniqueKeyRules.UniqueKeyTransition>();
        var pkColumn = this.PrimaryKeyIndex >= 0 ? this.Columns[this.PrimaryKeyIndex] : null;
        var originals = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var finals = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var changed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (rows, updates) in changes)
        {
            foreach (var row in rows)
            {
                var identity = RowIdentity(row, pkColumn);
                if (identity is null)
                {
                    var final = new Dictionary<string, object>(row);
                    var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var update in updates)
                    {
                        final[update.Key] = update.Value;
                        touched.Add(update.Key);
                    }

                    transitions.Add(new UniqueKeyRules.UniqueKeyTransition(row, final, touched));
                    continue;
                }

                if (!finals.TryGetValue(identity, out var finalRow))
                {
                    finalRow = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                    originals[identity] = row;
                    finals[identity] = finalRow;
                    changed[identity] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                foreach (var update in updates)
                {
                    finalRow[update.Key] = update.Value;
                    changed[identity].Add(update.Key);
                }
            }
        }

        foreach (var (identity, finalRow) in finals)
        {
            transitions.Add(new UniqueKeyRules.UniqueKeyTransition(originals[identity], finalRow, changed[identity]));
        }

        return transitions;
    }

    /// <summary>The key values of <paramref name="row"/> over <paramref name="columns"/>.</summary>
    /// <param name="columns">The key columns.</param>
    /// <param name="row">The row.</param>
    /// <returns>The values, one per key column (NULL for a missing or NULL value).</returns>
    private Dictionary<string, object> KeyValues(List<string> columns, Dictionary<string, object> row)
    {
        var values = new Dictionary<string, object>(columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            values[column] = row.TryGetValue(column, out var value) ? value! : null!;
        }

        return values;
    }

    private static void ValidateKeyColumnChanges(
        IReadOnlyList<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)> changes,
        string column,
        Func<object, string> canonicalKey,
        Func<string, object, bool> isTaken,
        bool isPrimaryKey)
    {
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var released = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rows, updates) in changes)
        {
            if (rows.Count == 0 || !TryGetUpdateValue(updates, column, out var newValue) || newValue is null or DBNull)
            {
                continue;
            }

            var newKey = canonicalKey(newValue);
            if (rows.Count > 1)
            {
                throw isPrimaryKey
                    ? new InvalidOperationException(
                        $"Primary key violation: the UPDATE would give {rows.Count} rows the key {newKey}")
                    : DuplicateUniqueValue(column, newValue);
            }

            var oldValue = rows[0].TryGetValue(column, out var current) ? current : null;
            var oldKey = oldValue is null or DBNull ? null : canonicalKey(oldValue);
            if (oldKey is not null && string.Equals(oldKey, newKey, StringComparison.Ordinal))
            {
                continue; // the row keeps its own value
            }

            if (!claimed.Add(newKey) || (isTaken(newKey, newValue) && !released.Contains(newKey)))
            {
                throw isPrimaryKey
                    ? new InvalidOperationException($"Primary key violation: {newKey}")
                    : DuplicateUniqueValue(column, newValue);
            }

            if (oldKey is not null)
            {
                released.Add(oldKey);
            }
        }
    }

    /// <summary>
    /// Validates the key changes of a batched UPDATE (<c>UpdateMultipleCore</c>, the path <c>ExecuteBatchSQL</c> and the
    /// structured batch API take) before any operation is written. The scan for an operation that touches a key column
    /// allocates nothing; only those operations have their rows resolved.
    /// </summary>
    private void ValidateBatchKeyChanges(
        IReadOnlyList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (UpdateTouchesKeyColumns(operations[i].Updates))
            {
                ValidateBatchKeyChangesCore(operations);
                return;
            }
        }
    }

    private void ValidateBatchKeyChangesCore(
        IReadOnlyList<(string Where, string? KeyColumn, object? KeyValue, string? KeyLiteral, UpdateSet Updates)> operations)
    {
        var changes = new List<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)>();
        foreach (var (where, keyColumn, keyValue, keyLiteral, updates) in operations)
        {
            if (!UpdateTouchesKeyColumns(updates))
            {
                continue;
            }

            // The same WHERE text UpdateMultipleCore falls back to for a structured operation.
            string whereText;
            if (where.Length > 0 || keyColumn is null)
            {
                whereText = where;
            }
            else if (keyLiteral is not null)
            {
                whereText = keyColumn + " = " + keyLiteral;
            }
            else
            {
                whereText = BuildStructuredWhereText(keyColumn, keyValue);
            }

            changes.Add((ResolveUpdateRows(whereText).ConvertAll(r => r.Row), updates.ToDictionary()));
        }

        ValidateKeyChanges(changes);
    }

    /// <summary>The uniquely indexed columns other than the primary key (which has its own index and check).</summary>
    private List<string> UniqueIndexedColumns()
    {
        var columns = new List<string>();
        foreach (var (column, metadata) in this.registeredIndexes)
        {
            if (metadata.IsUnique && !IsPrimaryKeyColumn(column))
            {
                columns.Add(column);
            }
        }

        return columns;
    }

    /// <summary>
    /// The multi-column UNIQUE constraints and composite UNIQUE index definitions, with their columns resolved to the
    /// table's own names. A constraint or definition that names a missing column, or includes the primary key (and so
    /// can never be violated), is left out.
    /// </summary>
    private List<List<string>> CompositeUniqueConstraints()
    {
        var result = new List<List<string>>();
        foreach (var constraint in this.UniqueConstraints)
        {
            if (constraint.Count > 1 && ResolveCompositeConstraint(constraint) is { } columns)
            {
                result.Add(columns);
            }
        }

        // A composite UNIQUE index is enforced by the same tuple check (issue #910): `CREATE UNIQUE INDEX ux ON t (a, b)`
        // and a repeated `(a, b)` row are as much a duplicate as one under `UNIQUE (a, b)` in CREATE TABLE.
        foreach (var definitionColumns in this.compositeUniqueDefinitionColumns)
        {
            if (ResolveCompositeConstraint(definitionColumns) is { } columns)
            {
                result.Add(columns);
            }
        }

        return result;
    }

    private List<string>? ResolveCompositeConstraint(List<string> constraint)
    {
        var columns = new List<string>(constraint.Count);
        foreach (var name in constraint)
        {
            var column = this.Columns.Find(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (column is null || IsPrimaryKeyColumn(column))
            {
                return null;
            }

            columns.Add(column);
        }

        return columns;
    }

    /// <summary>
    /// The stored rows whose values in every column of <paramref name="constraint"/> equal <paramref name="values"/>,
    /// found through the hash index on the constraint's first column.
    /// </summary>
    private List<Dictionary<string, object>> FindCompositeKeyHolders(List<string> constraint, Dictionary<string, object> values)
    {
        var holders = new List<Dictionary<string, object>>();
        var seed = constraint[0];
        foreach (var candidate in this.registeredIndexes.ContainsKey(seed)
                     ? FindByIndex(seed, values[seed])
                     : SelectInternal(null, orderBy: null, asc: true, noEncrypt: false))
        {
            bool match = true;
            foreach (var column in constraint)
            {
                candidate.TryGetValue(column, out var stored);
                if (!CompositeComponentEquals(column, stored, values[column]))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                holders.Add(candidate);
            }
        }

        return holders;
    }

    private bool CompositeComponentEquals(string column, object? stored, object? value) =>
        stored is not null and not DBNull && value is not null and not DBNull &&
        string.Equals(UniqueKey(column, stored), UniqueKey(column, value), StringComparison.Ordinal);

    /// <summary>
    /// Checks that a <c>UNIQUE</c> index can be created over the rows the table holds now, without registering
    /// anything — the directory-layout twin of <see cref="SingleFileTable.VerifyUniqueIndexCanBeCreated"/> (issue #978,
    /// outside review E.5). SQLite refuses the statement when the data already violates the key; registering the index
    /// anyway left a "unique" index over duplicate rows. A NULL in any key column never conflicts, as in SQLite.
    /// </summary>
    /// <param name="columns">The index's columns, in declaration order.</param>
    /// <param name="filter">
    /// The predicate of a filtered index (issue #936), or <see langword="null"/> for an index over all rows. A filtered
    /// index only covers the rows the predicate selects, so only those rows can violate it.
    /// </param>
    /// <exception cref="InvalidOperationException">A column does not exist, or the rows already contain a duplicate.</exception>
    void ITable.VerifyUniqueIndexCanBeCreated(IReadOnlyList<string> columns, string? filter) =>
        VerifyUniqueIndexCanBeCreated(columns, filter);

    void ITable.RefreshUniqueConstraintIndexes(bool dropped)
    {
        if (dropped)
        {
            ResetUniqueConstraintIndexes();
        }
        else
        {
            EnsureUniqueConstraintIndexes();
        }
    }

    bool ITable.CanUseBatchedInsert => this.CanUseBatchedInsert;

    object? ITable.FindConflictingKey(Dictionary<string, object> row, IReadOnlyList<string>? conflictTargetColumns)
    {
        bool pkTargeted = conflictTargetColumns is null ||
            conflictTargetColumns.Count == 0 ||
            (this.PrimaryKeyIndex >= 0 && this.PrimaryKeyIndex < this.Columns.Count &&
             conflictTargetColumns.Contains(this.Columns[this.PrimaryKeyIndex], StringComparer.OrdinalIgnoreCase));
        if (pkTargeted && this.FindPrimaryKeyConflictValue(row) is { } pkConflict)
        {
            return pkConflict;
        }

        var targets = conflictTargetColumns is null ? null : new List<string>(conflictTargetColumns);
        return TryGetConflictingUniquePrimaryKey(row, targets, out var conflictingPrimaryKey) && conflictingPrimaryKey is not null
            ? conflictingPrimaryKey
            : null;
    }

    bool ITable.InsertWouldConflict(Dictionary<string, object> row) =>
        this.FindPrimaryKeyConflictValue(row) is not null ||
        (TryGetConflictingUniquePrimaryKey(row, conflictTargetColumns: null, out var uniqueConflictingPk) &&
         uniqueConflictingPk is not null);

    int ITable.DeleteRowsConflictingWithInsert(Dictionary<string, object> row)
    {
        int removed = 0;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            object? conflicting = this.FindPrimaryKeyConflictValue(row);
            if (conflicting is null &&
                TryGetConflictingUniquePrimaryKey(row, conflictTargetColumns: null, out var uniqueConflictingPk) &&
                uniqueConflictingPk is not null)
            {
                conflicting = uniqueConflictingPk;
            }

            if (conflicting is null || !this.DeleteByPrimaryKey(conflicting))
            {
                break;
            }

            removed++;
        }

        return removed;
    }

    private object? FindPrimaryKeyConflictValue(Dictionary<string, object> row)
    {
        if (this.PrimaryKeyIndex < 0 || this.PrimaryKeyIndex >= this.Columns.Count)
        {
            return null;
        }

        var column = this.Columns[this.PrimaryKeyIndex];
        return row.TryGetValue(column, out var value) && value is not null and not DBNull &&
               this.FindByPrimaryKey(value) is not null
            ? value
            : null;
    }

    internal void VerifyUniqueIndexCanBeCreated(IReadOnlyList<string> columns, string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(columns);

        var keyColumns = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            var declared = this.Columns.Find(candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase));
            if (declared is null)
            {
                throw new InvalidOperationException($"no such column: {column}");
            }

            keyColumns.Add(declared);
        }

        var collations = keyColumns
            .Select(column =>
            {
                int ordinal = this.Columns.IndexOf(column);
                return ordinal >= 0 && ordinal < this.ColumnCollations.Count
                    ? this.ColumnCollations[ordinal]
                    : CollationType.Binary;
            })
            .ToArray();
        UniqueKeyRules.VerifyRowsUnique(
            SelectInternal(where: null, orderBy: null, asc: true, noEncrypt: false),
            keyColumns,
            collations,
            filter is null ? null : row => this.WhereEvaluator.Matches(row, filter),
            (columns, _) => throw new InvalidOperationException(
                $"UNIQUE constraint failed: {string.Join(", ", columns.Select(column => $"{Name}.{column}"))}"));
    }

    private static string? RowIdentity(Dictionary<string, object> row, string? pkColumn) =>
        pkColumn is not null && row.TryGetValue(pkColumn, out var pk) && pk is not null and not DBNull
            ? UniqueKey(pk)
            : null;

    private static InvalidOperationException DuplicateCompositeValue(List<string> constraint, Dictionary<string, object> values) =>
        new($"Duplicate key value ({string.Join(", ", constraint.ConvertAll(c => Convert.ToString(values[c], CultureInfo.InvariantCulture)))}) " +
            $"violates unique constraint on columns ({string.Join(", ", constraint)})");

    private bool IsPrimaryKeyColumn(string column) =>
        this.PrimaryKeyIndex >= 0 &&
        column.Equals(this.Columns[this.PrimaryKeyIndex], StringComparison.OrdinalIgnoreCase);

    /// <summary>Canonical unique-key text under the column's declared collation (shared rules, epic #989 step 2).</summary>
    private string UniqueKey(string column, object value)
    {
        int index = this.Columns.IndexOf(column);
        var collation = index >= 0 && index < this.ColumnCollations.Count
            ? this.ColumnCollations[index]
            : CollationType.Binary;
        return UniqueKeyRules.CanonicalPart(value, collation);
    }

    private static string UniqueKey(object value) =>
        value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool TryGetUpdateValue(UpdateSet updates, string column, out object? value)
    {
        if (updates.TryGetValue(column, out var exact))
        {
            value = exact;
            return true;
        }

        foreach (var (key, candidate) in updates) // NOSONAR:S3267 - SET lists are tiny; LINQ would allocate per call
        {
            if (key.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static InvalidOperationException DuplicateUniqueValue(string column, object value) =>
        new($"Duplicate key value '{value}' violates unique constraint on column '{column}'");
}
