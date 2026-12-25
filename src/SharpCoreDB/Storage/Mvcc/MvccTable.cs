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
/// and write goes through the ambient <see cref="MvccSession"/> transaction — with no scope a write is an autocommit
/// transaction of its own and a read looks through a snapshot lease (R2: a reader never waits for a writer). The
/// <c>WHERE</c> evaluator is the engine's own, injected by whoever builds the table; with none, a non-empty
/// <c>WHERE</c> is refused. Not in this slice (refused loudly): secondary indexes, other constraints, DDL.
/// </summary>
internal sealed class MvccTable : ITable
{
    private const string NoIndexMessage =
        "MvccTable: secondary indexes arrive with the next phase (the store's per-row version chain is the primary key index).";

    private const string NoDdlMessage = "MvccTable: ALTER TABLE on a multi-writer table arrives with the next phase.";

    private readonly MvccStore _store;
    private readonly Func<Dictionary<string, object>, string?, bool>? _matches;
    private readonly Dictionary<string, long> _columnUsage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> _metadata = new(StringComparer.Ordinal);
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

    /// <summary>Creates a table over <paramref name="store"/>: the schema is fixed at creation (no DDL yet).</summary>
    /// <param name="store">The row store the table's versions live in.</param>
    /// <param name="name">The table name.</param>
    /// <param name="columns">The column names, in order.</param>
    /// <param name="columnTypes">The column types, in the same order.</param>
    /// <param name="primaryKeyIndex">The primary key column's index — a multi-writer table needs an explicit key.</param>
    /// <param name="matches">The engine's WHERE evaluator.</param>
    public MvccTable(
        MvccStore store,
        string name,
        IReadOnlyList<string> columns,
        IReadOnlyList<DataType> columnTypes,
        int primaryKeyIndex,
        Func<Dictionary<string, object>, string?, bool>? matches = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(columnTypes);
        if (columns.Count != columnTypes.Count)
        {
            throw new ArgumentException("columns and columnTypes must have the same length.", nameof(columnTypes));
        }

        if (primaryKeyIndex < 0 || primaryKeyIndex >= columns.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(primaryKeyIndex), "A multi-writer table needs an explicit primary key column.");
        }

        _store = store;
        Name = name;
        _columns = [.. columns];
        _columnTypes = [.. columnTypes];
        PrimaryKeyIndex = primaryKeyIndex;
        _matches = matches;
        _isAuto = [.. Enumerable.Repeat(false, columns.Count)];
        _isNotNull = [.. Enumerable.Repeat(false, columns.Count)];
        _defaultValues = [.. Enumerable.Repeat<object?>(null, columns.Count)];
        _columnCollations = [.. Enumerable.Repeat(CollationType.Binary, columns.Count)];
        _columnLocaleNames = [.. Enumerable.Repeat<string?>(null, columns.Count)];
        _foreignKeys = [];
        _uniqueConstraints = [];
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
    public int PrimaryKeyIndex { get; }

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
    public bool MatchesPredicate(Dictionary<string, object> row, string? where)
    {
        if (string.IsNullOrEmpty(where))
        {
            return true;
        }

        return _matches is null
            ? throw new NotSupportedException("MvccTable: a WHERE clause needs the engine's predicate evaluator, which was not given to this table.")
            : _matches(row, where);
    }

    /// <inheritdoc />
    public void Insert(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var key = RowKey(row);
        var encoded = BinaryRowSerializer.Serialize(row);
        RunWrite(transaction => _store.Set(transaction, Name, key, encoded));
        _cachedRowCount = -1;
    }

    /// <inheritdoc />
    public long[] InsertBatch(List<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        RunWrite(transaction =>
        {
            foreach (var row in rows)
            {
                _store.Set(transaction, Name, RowKey(row), BinaryRowSerializer.Serialize(row));
            }
        });
        _cachedRowCount = -1;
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
    public void Update(string? where, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        RunWrite(transaction =>
        {
            foreach (var row in ReadRowsIn(transaction))
            {
                if (!MatchesPredicate(row, where))
                {
                    continue;
                }

                var updated = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                foreach (var (column, value) in updates)
                {
                    updated[column] = value;
                }

                var oldKey = RowKey(row);
                var newKey = RowKey(updated);
                _store.Set(transaction, Name, newKey, BinaryRowSerializer.Serialize(updated));
                if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
                {
                    _store.Set(transaction, Name, oldKey, null);
                }
            }
        });
        _cachedRowCount = -1;
    }

    /// <inheritdoc />
    public void Delete(string? where)
    {
        RunWrite(transaction =>
        {
            foreach (var row in ReadRowsIn(transaction))
            {
                if (MatchesPredicate(row, where))
                {
                    _store.Set(transaction, Name, RowKey(row), null);
                }
            }
        });
        _cachedRowCount = -1;
    }

    /// <inheritdoc />
    public Dictionary<string, object>? FindByPrimaryKey(object key)
    {
        var keyText = KeyText(key);
        if (MvccSession.CurrentTransaction is { } transaction)
        {
            var bytes = _store.Read(transaction, Name, keyText);
            return bytes is null ? null : BinaryRowSerializer.Deserialize(bytes);
        }

        using var snapshot = _store.AcquireSnapshot();
        var visible = _store.ReadAt(snapshot.CommitLsn, Name, keyText);
        return visible is null ? null : BinaryRowSerializer.Deserialize(visible);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> FindByIndex(string column, object value) =>
        [.. ReadRows().Where(row => Equals(Lookup(row, column), value) ||
            string.Equals(Lookup(row, column)?.ToString(), value?.ToString(), StringComparison.Ordinal))];

    /// <inheritdoc />
    public bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var keyText = KeyText(key);
        var found = false;
        RunWrite(transaction =>
        {
            if (_store.Read(transaction, Name, keyText) is not { } bytes)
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
            _store.Set(transaction, Name, newKey, BinaryRowSerializer.Serialize(row));
            if (!string.Equals(newKey, keyText, StringComparison.Ordinal))
            {
                _store.Set(transaction, Name, keyText, null);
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
            if (_store.Read(transaction, Name, keyText) is null)
            {
                return;
            }

            found = true;
            _store.Set(transaction, Name, keyText, null);
        });
        return found;
    }

    /// <inheritdoc />
    public void CreateHashIndex(string columnName) => throw new NotSupportedException(NoIndexMessage);

    /// <inheritdoc />
    public void CreateHashIndex(string indexName, string columnName, bool isUnique = false) => throw new NotSupportedException(NoIndexMessage);

    /// <inheritdoc />
    public bool HasHashIndex(string columnName) => false;

    /// <inheritdoc />
    public (int UniqueKeys, int TotalRows, double AvgRowsPerKey)? GetHashIndexStatistics(string columnName) => null;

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
    public bool RemoveHashIndex(string columnName) => false;

    /// <inheritdoc />
    public void ClearAllIndexes()
    {
    }

    /// <inheritdoc />
    public long GetCachedRowCount() => _cachedRowCount >= 0 ? _cachedRowCount : _cachedRowCount = CountRows();

    /// <inheritdoc />
    public void RefreshRowCount() => _cachedRowCount = CountRows();

    /// <inheritdoc />
    public void CreateBTreeIndex(string columnName) => throw new NotSupportedException(NoIndexMessage);

    /// <inheritdoc />
    public void CreateBTreeIndex(string indexName, string columnName, bool isUnique = false) => throw new NotSupportedException(NoIndexMessage);

    /// <inheritdoc />
    public bool HasBTreeIndex(string columnName) => false;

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

    /// <summary>The rows the current flow sees: the ambient transaction's, the pinned snapshot's, or a fresh lease's.</summary>
    private List<Dictionary<string, object>> ReadRows()
    {
        if (MvccSession.CurrentTransaction is { } transaction)
        {
            return ReadRowsIn(transaction);
        }

        if (MvccSession.CurrentSnapshot is { } lease)
        {
            return ReadAt(lease.CommitLsn);
        }

        using var snapshot = _store.AcquireSnapshot();
        return ReadAt(snapshot.CommitLsn);
    }

    private List<Dictionary<string, object>> ReadAt(long snapshotLsn) =>
        [.. _store.ScanAt(snapshotLsn, Name).Select(static row => BinaryRowSerializer.Deserialize(row.Value))];

    private List<Dictionary<string, object>> ReadRowsIn(MvccTransaction transaction) =>
        [.. _store.Scan(transaction, Name).Select(static row => BinaryRowSerializer.Deserialize(row.Value))];

    /// <summary>
    /// Runs <paramref name="work"/> in the ambient transaction, or — with none — in a transaction of its own that
    /// commits at once (autocommit) or rolls back on failure.
    /// </summary>
    private void RunWrite(Action<MvccTransaction> work)
    {
        if (MvccSession.CurrentTransaction is { } transaction)
        {
            work(transaction);
            return;
        }

        var own = _store.Begin();
        try
        {
            work(own);
            _store.Commit(own);
        }
        catch
        {
            _store.Rollback(own);
            throw;
        }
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
