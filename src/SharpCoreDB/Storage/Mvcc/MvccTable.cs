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
    private const string NoIndexMessage =
        "MvccTable: secondary indexes arrive with the next phase (the store's per-row version chain is the primary key index).";

    private const string NoDdlMessage = "MvccTable: ALTER TABLE on a multi-writer table arrives with the next phase.";

    private readonly IMvccStore _store;
    private readonly Func<Dictionary<string, object>, string?, bool>? _matches;
    private readonly Table? _evaluator;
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

    /// <summary>Creates a table over <paramref name="store"/>; the schema is applied by <see cref="ApplySchema"/>.</summary>
    /// <param name="store">The row store the table's versions live in.</param>
    /// <param name="name">The table name.</param>
    /// <param name="columns">The column names, in order (empty until the DDL path applies the schema).</param>
    /// <param name="columnTypes">The column types, in the same order.</param>
    /// <param name="primaryKeyIndex">The primary key column's index — a multi-writer table needs an explicit key.</param>
    /// <param name="matches">The engine's WHERE evaluator, or <see langword="null"/> to use <paramref name="evaluator"/>.</param>
    /// <param name="evaluator">The engine's schema-and-predicate table (a schema-only <c>Table</c> the factory hands in):
    /// its <c>MatchesPredicate</c> is this table's WHERE evaluator, so a predicate means the same in both layouts.</param>
    public MvccTable(
        IMvccStore store,
        string name,
        IReadOnlyList<string> columns,
        IReadOnlyList<DataType> columnTypes,
        int primaryKeyIndex,
        Func<Dictionary<string, object>, string?, bool>? matches = null,
        Table? evaluator = null)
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
        _matches = matches;
        _evaluator = evaluator;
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
    public string? CreateSql { get; set; }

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
    public bool MatchesPredicate(Dictionary<string, object> row, string? where)
    {
        if (string.IsNullOrEmpty(where))
        {
            return true;
        }

        if (_evaluator is not null)
        {
            return _evaluator.MatchesPredicate(row, where);
        }

        return _matches is null
            ? throw new NotSupportedException("MvccTable: a WHERE clause needs the engine's predicate evaluator, which was not given to this table.")
            : _matches(row, where);
    }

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
        _evaluator?.ApplySchema(schema);
        _cachedRowCount = -1;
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
            foreach (var row in Decode(transaction.Scan(Name)))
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
                transaction.Write(Name, newKey, Encode(updated));
                if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
                {
                    transaction.Write(Name, oldKey, null);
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
            foreach (var row in Decode(transaction.Scan(Name)))
            {
                if (MatchesPredicate(row, where))
                {
                    transaction.Write(Name, RowKey(row), null);
                }
            }
        });
        _cachedRowCount = -1;
    }

    /// <inheritdoc />
    public Dictionary<string, object>? FindByPrimaryKey(object key)
    {
        var keyText = KeyText(key);
        if (MvccContext.CurrentTransaction is { } transaction)
        {
            var bytes = transaction.Read(Name, keyText);
            return bytes is null ? null : BinaryRowSerializer.Deserialize(bytes);
        }

        if (MvccContext.CurrentSnapshot is { } pinned)
        {
            var pinnedBytes = pinned.Read(Name, keyText);
            return pinnedBytes is null ? null : BinaryRowSerializer.Deserialize(pinnedBytes);
        }

        using var snapshot = _store.AcquireSnapshot();
        var visible = snapshot.Read(Name, keyText);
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
        if (MvccContext.CurrentTransaction is { } transaction)
        {
            work(transaction);
            return;
        }

        using var own = _store.Begin();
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
