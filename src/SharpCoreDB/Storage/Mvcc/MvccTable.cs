// <copyright file="MvccTable.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Core.Serialization;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// A table on the MVCC row store (phase 2b-2 of requirement R-CW): the <see cref="ITable"/> the SQL layer already
/// speaks, backed by <see cref="MvccStore"/> instead of the single-writer record files. A row is
/// <see cref="BinaryRowSerializer"/> bytes under its primary key as text, one version chain per key, and every read
/// and write goes through the ambient <see cref="MvccContext"/> transaction — with no scope a write is an autocommit
/// transaction of its own and a read looks through a snapshot lease (R2: a reader never waits for a writer). The
/// <c>WHERE</c> evaluator is the engine's own, injected by whoever builds the table; with none, a non-empty
/// <c>WHERE</c> is refused. Not in this slice (refused loudly): secondary indexes, other constraints, DDL.
/// </summary>
internal sealed class MvccTable : ITable
{
    private const string NoDdlMessage = "MvccTable: ALTER TABLE on a multi-writer table arrives with the next phase.";

    private const string NoUniqueIndexMessage =
        "MvccTable: a UNIQUE index arrives with a later phase — the primary key is the enforced key.";

    private readonly IMvccStore _store;

    // The engine's WHERE evaluator, shared with the single-writer Table (phase 2b-2 slice 7): the predicate semantics
    // live in SqlWhereEvaluator, which reads this table's schema through the delegates below — no shadow table.
    private readonly SqlWhereEvaluator _whereEvaluator;
    private readonly Dictionary<string, long> _columnUsage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> _metadata = new(StringComparer.Ordinal);

    // Secondary indexes (phase 2b-2, slice 6): the declared definitions and, per indexed column, the value → row keys
    // map. The map is rebuilt from the rows the current context sees whenever a write touched the table since the last
    // build — an index only ever narrows the candidates, the row itself is re-read, so a stale entry can cost time but
    // never change an answer.
    private readonly List<PersistedIndexDto> _indexDefinitions = [];
    private readonly Dictionary<string, Dictionary<string, List<string>>> _indexData = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _indexGate = new();
    private bool _indexesDirty = true;
    private readonly List<string> _columns;
    private readonly List<DataType> _columnTypes;
    private readonly List<bool> _isAuto;
    private readonly List<bool> _isNotNull;
    private readonly List<object?> _defaultValues;
    private readonly List<CollationType> _columnCollations;
    private readonly List<string?> _columnLocaleNames;
    private readonly List<ForeignKeyConstraint> _foreignKeys;
    private readonly List<List<string>> _uniqueConstraints;
    private long _cachedRowCount = -1;

    /// <summary>Creates a table over <paramref name="store"/>; the schema is applied by <see cref="ApplySchema"/>.
    /// A <c>WHERE</c> clause is evaluated by the engine's shared <see cref="SqlWhereEvaluator"/> over this table's own
    /// schema, so a predicate means the same here as it does on a single-writer table.</summary>
    /// <param name="store">The row store the table's versions live in.</param>
    /// <param name="name">The table name.</param>
    /// <param name="columns">The column names, in order (empty until the DDL path applies the schema).</param>
    /// <param name="columnTypes">The column types, in the same order.</param>
    /// <param name="primaryKeyIndex">The primary key column's index — a multi-writer table needs an explicit key.</param>
    public MvccTable(
        IMvccStore store,
        string name,
        IReadOnlyList<string> columns,
        IReadOnlyList<DataType> columnTypes,
        int primaryKeyIndex)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(columnTypes);
        if (columns.Count != columnTypes.Count)
        {
            throw new ArgumentException("columns and columnTypes must have the same length.", nameof(columnTypes));
        }

        if (columns.Count > 0 && (primaryKeyIndex < 0 || primaryKeyIndex >= columns.Count))
        {
            throw new ArgumentOutOfRangeException(
                nameof(primaryKeyIndex), "A multi-writer table needs an explicit primary key column.");
        }

        _store = store;
        Name = name;
        _columns = [.. columns];
        _columnTypes = [.. columnTypes];
        PrimaryKeyIndex = primaryKeyIndex;
        _isAuto = [.. Enumerable.Repeat(false, columns.Count)];
        _isNotNull = [.. Enumerable.Repeat(false, columns.Count)];
        _defaultValues = [.. Enumerable.Repeat<object?>(null, columns.Count)];
        _columnCollations = [.. Enumerable.Repeat(CollationType.Binary, columns.Count)];
        _columnLocaleNames = [.. Enumerable.Repeat<string?>(null, columns.Count)];
        _foreignKeys = [];
        _uniqueConstraints = [];
        _whereEvaluator = new SqlWhereEvaluator(() => _columns, () => _columnCollations, () => _columnLocaleNames);
    }

    /// <inheritdoc />
    public string Name { get; set; }

    /// <inheritdoc />
    public List<string> Columns => _columns;

    /// <inheritdoc />
    public List<DataType> ColumnTypes => _columnTypes;

    /// <inheritdoc />
    public string DataFile { get; set; } = string.Empty;

    /// <inheritdoc />
    public string? CreateSql { get; set; }

    /// <inheritdoc />
    public string? GetDeclaredColumnType(string columnName) => SqlPragma.DeclaredTypeOrNull(this, columnName);

    /// <inheritdoc />
    public int PrimaryKeyIndex { get; private set; }

    /// <inheritdoc />
    public bool HasInternalRowId => false;

    /// <inheritdoc />
    public List<bool> IsAuto => _isAuto;

    /// <inheritdoc />
    public List<bool> IsNotNull => _isNotNull;

    /// <inheritdoc />
    public List<object?> DefaultValues => _defaultValues;

    /// <inheritdoc />
    public List<ForeignKeyConstraint> ForeignKeys => _foreignKeys;

    /// <inheritdoc />
    public List<List<string>> UniqueConstraints => _uniqueConstraints;

    /// <inheritdoc />
    public List<CollationType> ColumnCollations => _columnCollations;

    /// <inheritdoc />
    public List<string?> ColumnLocaleNames => _columnLocaleNames;

    /// <inheritdoc />
    public bool MatchesPredicate(Dictionary<string, object> row, string? where) => _whereEvaluator.Matches(row, where);

    /// <summary>
    /// Applies the schema the DDL path parsed (<c>CREATE TABLE</c>, and the persisted descriptor on a reopen). A
    /// multi-writer table needs an explicit primary key — the store's chain key is the key value — and refuses what it
    /// does not implement yet instead of silently ignoring it.
    /// </summary>
    /// <param name="schema">The parsed schema.</param>
    /// <exception cref="NotSupportedException">The schema needs a feature this table does not implement yet.</exception>
    public void ApplySchema(TableSchemaDefinition schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.HasInternalRowId || schema.PrimaryKeyIndex < 0 || schema.PrimaryKeyIndex >= schema.Columns.Count)
        {
            throw new NotSupportedException(
                $"MvccTable '{Name}': a multi-writer table needs an explicit PRIMARY KEY — a row is keyed by it. " +
                "(The hidden _rowid fallback is the single-writer engine's.)");
        }

        if (schema.IsAuto.Exists(static isAuto => isAuto))
        {
            throw new NotSupportedException(
                $"MvccTable '{Name}': AUTOINCREMENT / IDENTITY arrives with a later phase — give the key explicitly.");
        }

        if (schema.GeneratedColumnExpressions?.Exists(static expression => expression is not null) == true)
        {
            throw new NotSupportedException($"MvccTable '{Name}': generated columns arrive with a later phase.");
        }

        if (schema.ColumnCheckExpressions.Exists(static expression => expression is not null) ||
            schema.TableCheckConstraints.Count > 0)
        {
            throw new NotSupportedException($"MvccTable '{Name}': CHECK constraints arrive with a later phase.");
        }

        if (schema.UniqueConstraints.Count > 0 || schema.ForeignKeys.Count > 0)
        {
            throw new NotSupportedException(
                $"MvccTable '{Name}': UNIQUE and FOREIGN KEY constraints arrive with a later phase — only the PRIMARY KEY is enforced.");
        }

        _columns.Clear();
        _columns.AddRange(schema.Columns);
        _columnTypes.Clear();
        _columnTypes.AddRange(schema.ColumnTypes);
        PrimaryKeyIndex = schema.PrimaryKeyIndex;
        _isAuto.Clear();
        _isAuto.AddRange(schema.IsAuto);
        _isNotNull.Clear();
        _isNotNull.AddRange(schema.IsNotNull);
        _defaultValues.Clear();
        _defaultValues.AddRange(schema.DefaultValues);
        _columnCollations.Clear();
        _columnCollations.AddRange(schema.ColumnCollations);
        _columnLocaleNames.Clear();
        _columnLocaleNames.AddRange(schema.ColumnLocaleNames);
        _cachedRowCount = -1;
        _indexesDirty = true;
    }

    /// <inheritdoc />
    public void InitializeStorageEngine()
    {
        // Nothing to open: a multi-writer table's rows live in the store's already-recovered log.
    }

    /// <inheritdoc />
    public void Insert(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var key = RowKey(row);
        var encoded = Encode(row);
        RunWrite(transaction => transaction.Write(Name, key, encoded));
        _cachedRowCount = -1;

        // Issue #963: the row is committed, so a live vector index is told about it.
        NotifyVectorRowChanged(row);
    }

    /// <inheritdoc />
    public long[] InsertBatch(List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        RunWrite(transaction =>
        {
            foreach (var row in rows)
            {
                transaction.Write(Name, RowKey(row), Encode(row));
            }
        });
        _cachedRowCount = -1;

        // Issue #963: the rows are committed, so a live vector index is told about each of them.
        if (VectorQueryOptimizer is not null && VectorIndexColumns().Length > 0)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                NotifyVectorRowChanged(rows[i]);
            }
        }

        return [.. Enumerable.Range(0, rows.Count).Select(static index => (long)index)];
    }

    /// <inheritdoc />
    public long[] InsertBatchFromBuffer(ReadOnlySpan<byte> encodedData, int rowCount) => throw new NotSupportedException(NoDdlMessage);

    /// <inheritdoc />
    public List<Dictionary<string, object>> Select(string? where = null, string? orderBy = null, bool asc = true) =>
        Select(where, orderBy, asc, noEncrypt: false);

    /// <inheritdoc />
    public List<Dictionary<string, object>> Select(string? where, string? orderBy, bool asc, bool noEncrypt)
    {
        var rows = ReadRows();
        if (!string.IsNullOrEmpty(where))
        {
            rows = rows.FindAll(row => MatchesPredicate(row, where));
        }

        if (!string.IsNullOrEmpty(orderBy))
        {
            var column = orderBy.Trim().Trim('"', '[', ']', '`');
            rows.Sort((left, right) => CompareValues(Lookup(left, column), Lookup(right, column)) * (asc ? 1 : -1));
        }

        return rows;
    }

    /// <inheritdoc />
    public void Update(string? where, Dictionary<string, object> updates) =>
        _ = UpdateAffectedCount(where, updates);

    /// <inheritdoc />
    public int UpdateAffectedCount(string? where, Dictionary<string, object> updates) =>
        RunUpdate(row => MatchesPredicate(row, where), updates, []);

    /// <inheritdoc />
    public int UpdateAffectedCount(
        string? where,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed) =>
        RunUpdate(row => MatchesPredicate(row, where), updates, computed);

    /// <inheritdoc />
    public int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates) =>
        RunUpdate(rowPredicate, updates, []);

    /// <inheritdoc />
    public int UpdateAffectedCount(
        Func<Dictionary<string, object>, bool> rowPredicate,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed) =>
        RunUpdate(rowPredicate, updates, computed);

    /// <summary>
    /// The one UPDATE path of the table (issue #917, the reporter's real-server gaps on MultiWriter): the rows the
    /// predicate matches are read first, every value — the plain assignments and the per-row computed ones
    /// (<c>SET n = n + 1</c>, <c>SET state = (SELECT …)</c> of a <c>WITH … UPDATE … FROM</c> rewrite) is computed from
    /// the row as it was before the first write, and only then is each row written as a new version under its key.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="updates">The SET values that are the same for every row.</param>
    /// <param name="computed">The SET columns whose value is computed from the row, with the function computing it.</param>
    /// <returns>The number of affected rows.</returns>
    private int RunUpdate(
        Func<Dictionary<string, object>, bool> rowPredicate,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);

        var affected = 0;
        List<(string OldKey, Dictionary<string, object> Row)> writes = [];
        RunWrite(transaction =>
        {
            foreach (var row in Decode(transaction.Scan(Name)))
            {
                if (!rowPredicate(row))
                {
                    continue;
                }

                var updated = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                foreach (var (column, value) in updates)
                {
                    updated[column] = value;
                }

                foreach (var (column, compute) in computed)
                {
                    updated[column] = compute(row) ?? DBNull.Value;
                }

                writes.Add((RowKey(row), updated));
            }

            foreach (var (oldKey, updated) in writes)
            {
                var newKey = RowKey(updated);
                transaction.Write(Name, newKey, Encode(updated));
                if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
                {
                    transaction.Write(Name, oldKey, null);
                }
            }

            affected = writes.Count;
        });
        _cachedRowCount = -1;

        // Issue #963: the new row images are committed, so a live vector index is told about them — the rows of a
        // statement that moved an indexed vector, and only those.
        if (TouchesVectorIndexedColumn(updates, computed))
        {
            for (int i = 0; i < writes.Count; i++)
            {
                NotifyVectorRowChanged(writes[i].Row);
            }
        }

        return affected;
    }

    /// <summary>
    /// Whether a statement's SET list — the shared assignments and the per-row computed ones — moves a vector-indexed
    /// column (issue #963).
    /// </summary>
    /// <param name="updates">The shared assignments.</param>
    /// <param name="computed">The computed assignments.</param>
    /// <returns><see langword="true"/> when at least one vector-indexed column is assigned.</returns>
    private bool TouchesVectorIndexedColumn(
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed)
    {
        string[] columns = VectorIndexColumns();
        if (VectorRowChangeNotifier.Touches(columns, updates))
        {
            return true;
        }

        for (int i = 0; i < computed.Count; i++)
        {
            for (int c = 0; c < columns.Length; c++)
            {
                if (string.Equals(columns[c], computed[i].Key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <inheritdoc />
    public void Delete(string? where) => _ = DeleteAffectedRows(where);

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(string? where) =>
        DeleteAffectedRows(row => MatchesPredicate(row, where));

    /// <inheritdoc />
    public List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        List<Dictionary<string, object>> deleted = [];
        RunWrite(transaction =>
        {
            // The rows are collected before the first tombstone is written: the caller gets the pre-delete values, and
            // the predicate reads the state before the statement (issue #917: a DELETE through a subquery, as in
            // `DELETE … WHERE id IN (SELECT …)`, reached the interface's default and threw on MultiWriter).
            deleted = Decode(transaction.Scan(Name)).FindAll(row => rowPredicate(row));
            foreach (var row in deleted)
            {
                transaction.Write(Name, RowKey(row), null);
            }
        });
        _cachedRowCount = -1;

        // Issue #963: the rows are gone and committed, so a live vector index stops answering with them.
        if (deleted.Count > 0)
        {
            for (int i = 0; i < deleted.Count; i++)
            {
                NotifyVectorRowRemoved(deleted[i]);
            }
        }

        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Attached by the SQL parser, which is what created the vector index: every row this table commits is reported to it,
    /// so an optimised query answers the table as it is now (issue #963).
    /// </remarks>
    public IVectorQueryOptimizer? VectorQueryOptimizer { get; set; }

    /// <summary>The cached vector-indexed column names, or <see langword="null"/> when they must be read again.</summary>
    private string[]? _vectorIndexColumnCache;

    /// <summary>
    /// The columns this table declared a vector index on (issue #963) — cached, so a table without a vector index pays
    /// one null check per write.
    /// </summary>
    /// <returns>The indexed column names; empty when the table declares no vector index.</returns>
    private string[] VectorIndexColumns() =>
        _vectorIndexColumnCache ??=
            VectorRowChangeNotifier.VectorIndexColumns(this.RegisteredIndexDefinitions);

    /// <summary>Reports a row this table just committed to the live vector index (issue #963).</summary>
    /// <param name="row">The row as it now stands.</param>
    private void NotifyVectorRowChanged(Dictionary<string, object> row) =>
        VectorRowChangeNotifier.RowChanged(VectorQueryOptimizer, this, VectorIndexColumns(), row);

    /// <summary>Reports a row this table just deleted to the live vector index (issue #963).</summary>
    /// <param name="row">The deleted row as it was before the delete.</param>
    private void NotifyVectorRowRemoved(Dictionary<string, object> row) =>
        VectorRowChangeNotifier.RowRemoved(VectorQueryOptimizer, this, VectorIndexColumns(), row);

    /// <inheritdoc />
    public Dictionary<string, object>? FindByPrimaryKey(object key) => ReadKey(KeyText(key));

    /// <inheritdoc />
    public List<Dictionary<string, object>> FindByIndex(string column, object value)
    {
        if (!HasIndexOn(column))
        {
            // No index on the column: the scan every table without one does.
            return [.. ReadRows().Where(row => Equals(Lookup(row, column), value) ||
                string.Equals(Lookup(row, column)?.ToString(), value?.ToString(), StringComparison.Ordinal))];
        }

        // The index narrows the candidates to the row keys holding the value; each row is then re-read through the
        // reader's own context, so a row another writer just changed or removed can never leak through stale entries.
        EnsureIndexes();
        List<Dictionary<string, object>> found = [];
        var map = _indexData.TryGetValue(column, out var indexed) ? indexed : null;
        if (map is null || !map.TryGetValue(IndexKey(value), out var keys))
        {
            return found;
        }

        foreach (var key in keys.ToArray())
        {
            if (ReadKey(key) is { } row)
            {
                found.Add(row);
            }
        }

        return found;
    }

    /// <inheritdoc />
    public bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var keyText = KeyText(key);
        var found = false;
        RunWrite(transaction =>
        {
            if (transaction.Read(Name, keyText) is not { } bytes)
            {
                return;
            }

            found = true;
            var row = BinaryRowSerializer.Deserialize(bytes);
            foreach (var (column, value) in updates)
            {
                row[column] = value;
            }

            var newKey = RowKey(row);
            transaction.Write(Name, newKey, Encode(row));
            if (!string.Equals(newKey, keyText, StringComparison.Ordinal))
            {
                transaction.Write(Name, keyText, null);
            }
        });
        return found;
    }

    /// <inheritdoc />
    public bool DeleteByPrimaryKey(object key)
    {
        var keyText = KeyText(key);
        var found = false;
        RunWrite(transaction =>
        {
            if (transaction.Read(Name, keyText) is null)
            {
                return;
            }

            found = true;
            transaction.Write(Name, keyText, null);
        });
        return found;
    }

    /// <inheritdoc />
    public void CreateHashIndex(string columnName) => AddIndex(columnName, columnName);

    /// <inheritdoc />
    public void CreateHashIndex(string indexName, string columnName, bool isUnique = false)
    {
        if (isUnique)
        {
            throw new NotSupportedException(NoUniqueIndexMessage);
        }

        AddIndex(indexName, columnName);
    }

    /// <inheritdoc />
    public bool HasHashIndex(string columnName) => HasIndexOn(columnName);

    /// <inheritdoc />
    public (int UniqueKeys, int TotalRows, double AvgRowsPerKey)? GetHashIndexStatistics(string columnName)
    {
        if (!HasIndexOn(columnName))
        {
            return null;
        }

        EnsureIndexes();
        if (!_indexData.TryGetValue(columnName, out var map) || map.Count == 0)
        {
            return (0, 0, 0d);
        }

        var rows = 0;
        foreach (var keys in map.Values)
        {
            rows += keys.Count;
        }

        return (map.Count, rows, (double)rows / map.Count);
    }

    /// <inheritdoc />
    public IReadOnlyList<PersistedIndexDto> RegisteredIndexDefinitions
    {
        get
        {
            lock (_indexGate)
            {
                return [.. _indexDefinitions];
            }
        }
    }

    /// <inheritdoc />
    public void RegisterIndexDefinition(PersistedIndexDto definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Columns is not { Count: 1 } columns || string.IsNullOrEmpty(columns[0]))
        {
            throw new NotSupportedException(
                $"MvccTable '{Name}': a secondary index covers exactly one column — '{definition.Name}' declares " +
                $"{(definition.Columns?.Count ?? 0)}.");
        }

        if (definition.IsUnique)
        {
            throw new NotSupportedException(NoUniqueIndexMessage);
        }

        if (string.Equals(definition.Kind, PersistedIndexDto.VectorKind, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"MvccTable '{Name}': a vector index arrives with a later phase — '{definition.Name}' is {definition.Kind}.");
        }

        AddIndex(
            definition.Name ?? columns[0],
            columns[0],
            definition.Kind ?? PersistedIndexDto.HashKind,
            definition.Sql);
    }

    /// <inheritdoc />
    public bool RemoveIndexDefinition(string indexName) => RemoveIndex(indexName);

    /// <inheritdoc />
    public bool HasIndex(string nameOrColumn) =>
        HasIndexOn(nameOrColumn) ||
        _indexDefinitions.Exists(definition => string.Equals(definition.Name, nameOrColumn, StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public void IncrementColumnUsage(string columnName) => TrackColumnUsage(columnName);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, long> GetColumnUsage() => _columnUsage;

    /// <inheritdoc />
    public void TrackAllColumnsUsage()
    {
        foreach (var column in _columns)
        {
            TrackColumnUsage(column);
        }
    }

    /// <inheritdoc />
    public void TrackColumnUsage(string columnName)
    {
        lock (_columnUsage)
        {
            _columnUsage[columnName] = _columnUsage.GetValueOrDefault(columnName) + 1;
        }
    }

    /// <inheritdoc />
    public bool RemoveHashIndex(string columnName) => RemoveIndex(columnName);

    /// <inheritdoc />
    public void ClearAllIndexes()
    {
        lock (_indexGate)
        {
            _indexDefinitions.Clear();
            _indexData.Clear();
            _indexesDirty = true;
        }
    }

    /// <inheritdoc />
    public long GetCachedRowCount() => _cachedRowCount >= 0 ? _cachedRowCount : _cachedRowCount = CountRows();

    /// <inheritdoc />
    public void RefreshRowCount() => _cachedRowCount = CountRows();

    /// <inheritdoc />
    public void CreateBTreeIndex(string columnName) => AddIndex(columnName, columnName, PersistedIndexDto.BTreeKind);

    /// <inheritdoc />
    public void CreateBTreeIndex(string indexName, string columnName, bool isUnique = false)
    {
        if (isUnique)
        {
            throw new NotSupportedException(NoUniqueIndexMessage);
        }

        AddIndex(indexName, columnName, PersistedIndexDto.BTreeKind);
    }

    /// <inheritdoc />
    public bool HasBTreeIndex(string columnName) => HasIndexOn(columnName);

    /// <inheritdoc />
    public void Flush()
    {
    }

    /// <inheritdoc />
    public void AddColumn(ColumnDefinition columnDef) => throw new NotSupportedException(NoDdlMessage);

    /// <inheritdoc />
    public void DropColumn(string columnName) => throw new NotSupportedException(NoDdlMessage);

    /// <inheritdoc />
    public void RenameColumn(string oldName, string newName) => throw new NotSupportedException(NoDdlMessage);

    /// <inheritdoc />
    public void SetMetadata(string key, object value) => _metadata[key] = value;

    /// <inheritdoc />
    public object? GetMetadata(string key) => _metadata.TryGetValue(key, out var value) ? value : null;

    /// <inheritdoc />
    public bool RemoveMetadata(string key) => _metadata.Remove(key);

    /// <summary>The row's key text: its primary key value, invariant — the store's chain key.</summary>
    private string RowKey(Dictionary<string, object> row)
    {
        var column = _columns[PrimaryKeyIndex];
        if (!row.TryGetValue(column, out var value) || value is null or DBNull)
        {
            throw new InvalidOperationException($"Row has no value for primary key column '{column}'.");
        }

        return KeyText(value);
    }

    private static string KeyText(object? key) => key switch
    {
        null or DBNull => throw new InvalidOperationException("A row without a primary key value cannot be stored."),
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => key.ToString() ?? string.Empty,
    };

    /// <summary>The rows the current flow sees: the ambient transaction's, the pinned snapshot's, or a fresh snapshot's.</summary>
    private List<Dictionary<string, object>> ReadRows()
    {
        if (MvccContext.CurrentTransaction is { } transaction)
        {
            return Decode(transaction.Scan(Name));
        }

        if (MvccContext.CurrentSnapshot is { } pinned)
        {
            return Decode(pinned.Scan(Name));
        }

        using var snapshot = _store.AcquireSnapshot();
        return Decode(snapshot.Scan(Name));
    }

    /// <summary>The row under <paramref name="key"/> as the current flow sees it (its transaction's, its pinned snapshot's, or a fresh snapshot's).</summary>
    private Dictionary<string, object>? ReadKey(string key)
    {
        if (MvccContext.CurrentTransaction is { } transaction)
        {
            var bytes = transaction.Read(Name, key);
            return bytes is null ? null : BinaryRowSerializer.Deserialize(bytes);
        }

        if (MvccContext.CurrentSnapshot is { } pinned)
        {
            var pinnedBytes = pinned.Read(Name, key);
            return pinnedBytes is null ? null : BinaryRowSerializer.Deserialize(pinnedBytes);
        }

        using var snapshot = _store.AcquireSnapshot();
        var visible = snapshot.Read(Name, key);
        return visible is null ? null : BinaryRowSerializer.Deserialize(visible);
    }

    /// <summary>Whether an index (hash or B-tree) is declared on <paramref name="column"/>.</summary>
    private bool HasIndexOn(string column)
    {
        lock (_indexGate)
        {
            return _indexDefinitions.Exists(definition =>
                definition.Columns is { Count: 1 } columns &&
                string.Equals(columns[0], column, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Declares an index: the catalogue entry whose data is built from the rows on demand.</summary>
    private void AddIndex(string name, string column, string kind = PersistedIndexDto.HashKind, string? sql = null)
    {
        if (!_columns.Exists(candidate => string.Equals(candidate, column, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Column {column} does not exist in table {Name}");
        }

        lock (_indexGate)
        {
            if (_indexDefinitions.Exists(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _indexDefinitions.Add(new PersistedIndexDto
            {
                Name = name,
                Columns = [column],
                Kind = kind,
                IsUnique = false,
                Sql = sql ?? $"CREATE INDEX {name} ON {Name} ({column})",
            });
            _indexesDirty = true;
        }
    }

    /// <summary>Removes an index by its name or by its column; <see langword="false"/> when there is none.</summary>
    private bool RemoveIndex(string nameOrColumn)
    {
        lock (_indexGate)
        {
            var index = _indexDefinitions.FindIndex(definition =>
                string.Equals(definition.Name, nameOrColumn, StringComparison.OrdinalIgnoreCase) ||
                (definition.Columns is { Count: 1 } columns &&
                    string.Equals(columns[0], nameOrColumn, StringComparison.OrdinalIgnoreCase)));
            if (index < 0)
            {
                return false;
            }

            _indexDefinitions.RemoveAt(index);
            _indexData.Clear();
            _indexesDirty = true;
            return true;
        }
    }

    /// <summary>
    /// Rebuilds the index maps when a write touched the table since the last build: the maps hold the rows the current
    /// flow sees, so they are as fresh as the reader asking. The index gate is leaf-level — no store lock is taken
    /// before it.
    /// </summary>
    private void EnsureIndexes()
    {
        lock (_indexGate)
        {
            if (!_indexesDirty)
            {
                return;
            }

            var rows = ReadRows();
            _indexData.Clear();
            foreach (var definition in _indexDefinitions)
            {
                var column = definition.Columns![0];
                Dictionary<string, List<string>> map = new(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    var indexKey = IndexKey(Lookup(row, column));
                    if (!map.TryGetValue(indexKey, out var keys))
                    {
                        keys = [];
                        map[indexKey] = keys;
                    }

                    keys.Add(RowKey(row));
                }

                _indexData[column] = map;
            }

            _indexesDirty = false;
        }
    }

    /// <summary>The map key of a column value: the text a lookup passes in names the same key.</summary>
    private static string IndexKey(object? value) => value switch
    {
        null or DBNull => "\u0000null",
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// Encodes a row for the store. SQL's NULL arrives from the parser as <see cref="DBNull"/> and the serializer's
    /// type tags know only <see langword="null"/>: without this mapping a NULL column came back as the empty string
    /// (measured: an <c>INSERT</c> of <c>''</c> and <c>NULL</c> read back <c>""</c> for both after a reopen).
    /// </summary>
    private static byte[] Encode(Dictionary<string, object> row)
    {
        var hasDbNull = false;
        foreach (var (_, value) in row)
        {
            if (value is DBNull)
            {
                hasDbNull = true;
                break;
            }
        }

        if (!hasDbNull)
        {
            return BinaryRowSerializer.Serialize(row);
        }

        var normalized = new Dictionary<string, object>(row.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in row)
        {
            normalized[column] = value is DBNull ? null! : value;
        }

        return BinaryRowSerializer.Serialize(normalized);
    }

    private static List<Dictionary<string, object>> Decode(IReadOnlyList<MvccRow> rows) =>
        [.. rows.Select(static row => BinaryRowSerializer.Deserialize(row.Value))];

    /// <summary>
    /// Runs <paramref name="work"/> in the ambient transaction, or — with none — in a transaction of its own that
    /// commits at once (autocommit); disposing that transaction rolls it back when the work throws.
    /// </summary>
    private void RunWrite(Action<IMvccTransaction> work)
    {
        // Any write — even one that rolls back — makes the index maps suspect, so the next lookup rebuilds them.
        if (MvccContext.CurrentTransaction is { } transaction)
        {
            _indexesDirty = true;
            work(transaction);
            return;
        }

        using var own = _store.Begin();
        _indexesDirty = true;
        work(own);
        own.Commit();
    }

    private long CountRows() => ReadRows().Count;

    private static object? Lookup(Dictionary<string, object> row, string column)
    {
        if (row.TryGetValue(column, out var value))
        {
            return value;
        }

        foreach (var (name, cell) in row)
        {
            if (string.Equals(name, column, StringComparison.OrdinalIgnoreCase))
            {
                return cell;
            }
        }

        return null;
    }

    private static int CompareValues(object? left, object? right)
    {
        if (left is null or DBNull)
        {
            return right is null or DBNull ? 0 : -1;
        }

        if (right is null or DBNull)
        {
            return 1;
        }

        if (left is IComparable comparable && left.GetType() == right.GetType())
        {
            return comparable.CompareTo(right);
        }

        return string.Compare(left.ToString(), right.ToString(), StringComparison.Ordinal);
    }
}
