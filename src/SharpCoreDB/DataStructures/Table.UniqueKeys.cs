// <copyright file="Table.UniqueKeys.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Globalization;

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

    private void ValidateUniqueValues(int rowCount, Func<int, string, object?> valueAt)
    {
        foreach (var column in UniqueIndexedColumns())
        {
            EnsureIndexLoaded(column);
            this.hashIndexes.TryGetValue(column, out var hashIndex);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int r = 0; r < rowCount; r++)
            {
                var value = valueAt(r, column);
                if (value is null or DBNull)
                {
                    continue; // NULLs never conflict, as in SQLite
                }

                if (!seen.Add(UniqueKey(column, value)) || (hashIndex is not null && HashIndexHoldsLiveRow(hashIndex, value)))
                {
                    throw DuplicateUniqueValue(column, value);
                }
            }
        }

        foreach (var constraint in CompositeUniqueConstraints())
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            for (int r = 0; r < rowCount; r++)
            {
                values.Clear();
                foreach (var column in constraint)
                {
                    values[column] = valueAt(r, column)!;
                }

                var key = CompositeKey(constraint, values);
                if (key is null)
                {
                    continue; // a NULL in any column never conflicts, as in SQLite
                }

                if (!seen.Add(key) || FindCompositeKeyHolders(constraint, values).Count > 0)
                {
                    throw DuplicateCompositeValue(constraint, values);
                }
            }
        }

        this.ValidateFilteredUniqueValues(rowCount, valueAt);
    }

    /// <summary>
    /// Validates the filtered <c>UNIQUE</c> index definitions (issue #936): a row the predicate excludes is not in the
    /// index at all — it conflicts with nothing and nothing conflicts with it — while a row the predicate includes must
    /// hold a key no other matching row holds. The predicate is evaluated with the engine's own WHERE semantics (the
    /// evaluator <c>SELECT</c> uses, memoized per unique predicate text), and the candidate rows come from the
    /// non-unique hash index the definition registered, so the check is an index lookup, not a scan.
    /// </summary>
    /// <param name="rowCount">The number of rows the statement writes.</param>
    /// <param name="valueAt">The value of a column in row <c>r</c>.</param>
    private void ValidateFilteredUniqueValues(int rowCount, Func<int, string, object?> valueAt)
    {
        if (this.filteredUniqueDefinitions.Count == 0)
        {
            return;
        }

        var row = new Dictionary<string, object>(this.Columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var definition in this.filteredUniqueDefinitions)
        {
            if (this.ResolveCompositeConstraint(definition.Columns) is not { } columns)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = new Dictionary<string, object>(columns.Count, StringComparer.OrdinalIgnoreCase);
            for (int r = 0; r < rowCount; r++)
            {
                row.Clear();
                foreach (var column in this.Columns)
                {
                    row[column] = valueAt(r, column)!;
                }

                if (!this.WhereEvaluator.Matches(row, definition.Filter))
                {
                    continue; // not in the index: the predicate excludes this row
                }

                values.Clear();
                foreach (var column in columns)
                {
                    values[column] = row[column];
                }

                if (this.CompositeKey(columns, values) is not { } key)
                {
                    continue; // a NULL in a key column never conflicts, as in SQLite
                }

                if (!seen.Add(key) || this.HasMatchingHolder(columns, values, definition.Filter))
                {
                    throw DuplicateCompositeValue(columns, values);
                }
            }
        }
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
        ValidateUniqueValues(1, (_, column) => row.TryGetValue(column, out var value) ? value : null);

    private void ValidateUniqueValuesCore(IReadOnlyList<Dictionary<string, object>> rows) =>
        ValidateUniqueValues(rows.Count, (r, column) => rows[r].TryGetValue(column, out var value) ? value : null);

    private void ValidateUniqueValuesCore(object[][] rows) =>
        ValidateUniqueValues(rows.Length, (r, column) =>
        {
            int index = this.Columns.IndexOf(column);
            return index >= 0 && index < rows[r].Length ? rows[r][index] : null;
        });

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

        foreach (var column in UniqueIndexedColumns())
        {
            EnsureIndexLoaded(column);
            this.hashIndexes.TryGetValue(column, out var hashIndex);
            ValidateKeyColumnChanges(
                changes,
                column,
                value => UniqueKey(column, value),
                (_, value) => hashIndex is not null && hashIndex.ContainsKey(value),
                isPrimaryKey: false);
        }

        foreach (var constraint in CompositeUniqueConstraints())
        {
            ValidateCompositeKeyChanges(changes, constraint);
        }

        // Issue #936: a filtered UNIQUE index is judged the same way, with its predicate deciding which rows are in it.
        foreach (var definition in this.filteredUniqueDefinitions)
        {
            this.ValidateFilteredKeyChanges(changes, definition);
        }
    }

    /// <summary>
    /// Validates a statement's changes against one filtered <c>UNIQUE</c> index definition (issue #936). The statement is
    /// judged by its end state, as for a tuple constraint: a row whose final values satisfy the predicate must hold a key
    /// no other matching row holds, and a row the predicate excludes — before or after the change — is not in the index
    /// at all, so it neither claims a key nor blocks one.
    /// </summary>
    /// <param name="changes">Each change's matched rows and SET values, in execution order.</param>
    /// <param name="definition">The filtered unique definition.</param>
    private void ValidateFilteredKeyChanges(
        IReadOnlyList<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)> changes,
        FilteredUniqueDefinition definition)
    {
        if (this.ResolveCompositeConstraint(definition.Columns) is not { } columns)
        {
            return;
        }

        var pkColumn = this.PrimaryKeyIndex >= 0 ? this.Columns[this.PrimaryKeyIndex] : null;
        var finalRows = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var originalRows = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        int anonymous = 0;
        foreach (var (rows, updates) in changes)
        {
            foreach (var row in rows)
            {
                var identity = RowIdentity(row, pkColumn) ?? $"#{anonymous++}";
                if (!finalRows.TryGetValue(identity, out var final))
                {
                    final = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                    finalRows[identity] = final;
                    originalRows[identity] = row;
                }

                foreach (var update in updates)
                {
                    final[update.Key] = update.Value;
                }
            }
        }

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (identity, final) in finalRows)
        {
            if (!this.WhereEvaluator.Matches(final, definition.Filter) || this.RowKey(columns, final) is not { } key)
            {
                continue; // outside the index after the change, or a NULL key, which never conflicts
            }

            if (!claimed.Add(key))
            {
                throw DuplicateCompositeValue(columns, this.KeyValues(columns, final));
            }

            var original = originalRows[identity];
            if (this.WhereEvaluator.Matches(original, definition.Filter)
                && string.Equals(key, this.RowKey(columns, original), StringComparison.Ordinal))
            {
                continue; // the row keeps its own key and stays in the index
            }

            foreach (var holder in this.FindCompositeKeyHolders(columns, this.KeyValues(columns, final)))
            {
                if (!this.WhereEvaluator.Matches(holder, definition.Filter))
                {
                    continue; // a row outside the index does not block the key
                }

                var holderIdentity = RowIdentity(holder, pkColumn);
                if (holderIdentity is null || !finalRows.ContainsKey(holderIdentity))
                {
                    throw DuplicateCompositeValue(columns, this.KeyValues(columns, final));
                }
            }
        }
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

    /// <summary>The composite key of <paramref name="row"/> over <paramref name="columns"/>, or <c>null</c> when a key column is NULL.</summary>
    /// <param name="columns">The key columns.</param>
    /// <param name="row">The row.</param>
    /// <returns>The tuple key, or <see langword="null"/>.</returns>
    private string? RowKey(List<string> columns, Dictionary<string, object> row) =>
        this.CompositeKey(columns, this.KeyValues(columns, row));

    /// <summary>
    /// Validates the changes to one multi-column UNIQUE constraint. The statement is judged by its end state: every
    /// touched row's key after all its SET lists (a later change sees an earlier one) must be unique among the touched
    /// rows, and a changed key may be held by no untouched row — a row the statement moves away from a key releases it.
    /// </summary>
    private void ValidateCompositeKeyChanges(
        IReadOnlyList<(IReadOnlyList<Dictionary<string, object>> Rows, Dictionary<string, object> Updates)> changes,
        List<string> constraint)
    {
        var pkColumn = this.PrimaryKeyIndex >= 0 ? this.Columns[this.PrimaryKeyIndex] : null;
        var finalValues = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        var originalKeys = new Dictionary<string, string?>(StringComparer.Ordinal);
        int anonymous = 0;
        foreach (var (rows, updates) in changes)
        {
            if (!TouchesAnyColumn(updates, constraint))
            {
                continue;
            }

            foreach (var row in rows)
            {
                var identity = RowIdentity(row, pkColumn) ?? $"#{anonymous++}";
                if (!finalValues.TryGetValue(identity, out var values))
                {
                    values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var column in constraint)
                    {
                        values[column] = row.TryGetValue(column, out var current) ? current : null!;
                    }

                    finalValues[identity] = values;
                    originalKeys[identity] = CompositeKey(constraint, values);
                }

                foreach (var column in constraint)
                {
                    if (TryGetUpdateValue(updates, column, out var newValue))
                    {
                        values[column] = newValue!;
                    }
                }
            }
        }

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (identity, values) in finalValues)
        {
            var key = CompositeKey(constraint, values);
            if (key is null)
            {
                continue;
            }

            if (!claimed.Add(key))
            {
                throw DuplicateCompositeValue(constraint, values);
            }

            if (string.Equals(key, originalKeys[identity], StringComparison.Ordinal))
            {
                continue; // the row keeps its own key
            }

            foreach (var holder in FindCompositeKeyHolders(constraint, values))
            {
                var holderIdentity = RowIdentity(holder, pkColumn);
                if (holderIdentity is null || !finalValues.ContainsKey(holderIdentity))
                {
                    throw DuplicateCompositeValue(constraint, values);
                }
            }
        }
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

    /// <summary>The composite key of <paramref name="values"/>, or <c>null</c> when any of its columns is NULL.</summary>
    private string? CompositeKey(List<string> constraint, Dictionary<string, object> values)
    {
        var parts = new object?[constraint.Count];
        var collations = new CollationType[constraint.Count];
        for (int i = 0; i < constraint.Count; i++)
        {
            parts[i] = values.TryGetValue(constraint[i], out var value) ? value : null;
            int ordinal = this.Columns.IndexOf(constraint[i]);
            collations[i] = ordinal >= 0 && ordinal < this.ColumnCollations.Count
                ? this.ColumnCollations[ordinal]
                : CollationType.Binary;
        }

        return UniqueKeyRules.CompositeKey(parts, collations);
    }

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

    private static bool TouchesAnyColumn(Dictionary<string, object> updates, List<string> columns)
    {
        foreach (var column in columns)
        {
            if (TryGetUpdateValue(updates, column, out _))
            {
                return true;
            }
        }

        return false;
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
