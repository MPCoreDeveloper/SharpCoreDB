// <copyright file="TableDirectoryManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using SharpCoreDB.DataStructures;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

/// <summary>
/// A persisted column definition plus the variable tail the format reserves after its fixed entry: the declared default
/// (issue #546) and then the schema extras — the column's <c>CHECK</c> expression and the locale name of a
/// <c>LOCALE</c> collation. The tail is part of the table directory format
/// (<c>FIXED_SIZE + DefaultValueLength + CheckLength</c> bytes per column); a file written before a field was persisted
/// has a zero length there, which reads back as "not declared" — the behaviour those files had.
/// </summary>
/// <param name="Entry">The fixed 48-byte column entry.</param>
/// <param name="DefaultValue">The declared constant default, when one was persisted.</param>
/// <param name="DefaultExpression">The declared default expression, when one was persisted.</param>
/// <param name="CheckExpression">The column-level CHECK expression, when one was persisted.</param>
/// <param name="LocaleName">The locale name of a LOCALE collation, when one was persisted.</param>
internal readonly record struct PersistedColumn(
    ColumnDefinitionEntry Entry,
    object? DefaultValue,
    string? DefaultExpression,
    string? CheckExpression = null,
    string? LocaleName = null);

/// <summary>
/// Manages table metadata storage in single-file (.scdb) databases.
/// Handles table directory block operations and schema persistence.
/// C# 15: Uses modern patterns with spans and zero-allocation parsing.
/// </summary>
internal sealed class TableDirectoryManager : IDisposable
{
    private readonly SingleFileStorageProvider _provider;
    private readonly ulong _tableDirOffset;
    private readonly ulong _tableDirLength;
    private readonly Dictionary<string, TableMetadataEntry> _tableCache;
    private readonly Lock _lock = new();
    private bool _isDirty;
    private bool _disposed;

    internal bool IsDirty
    {
        get
        {
            lock (_lock)
            {
                return _isDirty;
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableDirectoryManager"/> class.
    /// </summary>
    /// <param name="provider">The storage provider</param>
    /// <param name="tableDirOffset">Offset to table directory block</param>
    /// <param name="tableDirLength">Length of table directory block</param>
    public TableDirectoryManager(SingleFileStorageProvider provider, ulong tableDirOffset, ulong tableDirLength)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _tableDirOffset = tableDirOffset;
        _tableDirLength = tableDirLength;
        _tableCache = new Dictionary<string, TableMetadataEntry>(StringComparer.OrdinalIgnoreCase);
        
        LoadTableDirectory();
    }

    /// <summary>
    /// Gets all table names in the database.
    /// </summary>
    public IEnumerable<string> GetTableNames()
    {
        lock (_lock)
        {
            return _tableCache.Keys.ToList();
        }
    }

    /// <summary>
    /// Checks if a table exists.
    /// </summary>
    /// <param name="tableName">Name of the table</param>
    /// <returns>True if table exists</returns>
    public bool TableExists(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        
        lock (_lock)
        {
            return _tableCache.ContainsKey(tableName);
        }
    }

    /// <summary>
    /// Gets table metadata for the specified table.
    /// </summary>
    /// <param name="tableName">Name of the table</param>
    /// <returns>Table metadata or null if not found</returns>
    public TableMetadataEntry? GetTableMetadata(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        
        lock (_lock)
        {
            return _tableCache.TryGetValue(tableName, out var metadata) ? metadata : null;
        }
    }

    /// <summary>
    /// Creates a new table in the directory.
    /// </summary>
    /// <param name="table">Table definition</param>
    /// <param name="dataBlockOffset">Offset to table data block</param>
    /// <param name="columnDefinitions">Column definitions</param>
    /// <param name="indexDefinitions">Index definitions</param>
    /// <param name="defaultValues">Declared default values per column, when known (issue #546).</param>
    /// <param name="defaultExpressions">Declared default expressions per column, when known (issue #546).</param>
    public void CreateTable(ITable table, ulong dataBlockOffset,
        List<ColumnDefinitionEntry> columnDefinitions, List<IndexDefinitionEntry> indexDefinitions,
        IReadOnlyList<object?>? defaultValues = null, IReadOnlyList<string?>? defaultExpressions = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        
        var metadata = new TableMetadataEntry
        {
            TableId = GetTableId(table.Name),
            // §4b: persist the table's inline capacity, which is part of its record layout. Read from the table itself
            // (ITable.FixedWidthInlineValueBytes) so the create path cannot drift from the layout the rows are written
            // with; it lands in the entry's reserved area, so older files read 0 = the historical layout.
            FixedWidthInlineValueBytes = table.FixedWidthInlineValueBytes,
            DataBlockOffset = dataBlockOffset,
            PrimaryKeyIndexOffset = 0, // Will be set when PK index is created
            RecordCount = 0,
            ColumnCount = (uint)columnDefinitions.Count,
            HashIndexCount = (uint)indexDefinitions.Count(d => d.IndexType == 0),
            BTreeIndexCount = (uint)indexDefinitions.Count(d => d.IndexType == 1),
            ColumnDefsOffset = 0, // Will be set after storing column defs
            IndexDefsOffset = 0,   // Will be set after storing index defs
            CreatedTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ModifiedTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        
        // Set table name
        SetTableName(ref metadata, table.Name);
        
        // Store column definitions
        metadata.ColumnDefsOffset = StoreColumnDefinitions(table, columnDefinitions, defaultValues, defaultExpressions);
        
        // Store index definitions
        metadata.IndexDefsOffset = StoreIndexDefinitions(table.Name, indexDefinitions);
        
        lock (_lock)
        {
            _tableCache[table.Name] = metadata;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Updates table metadata (e.g., record count, modification time).
    /// </summary>
    /// <param name="tableName">Name of the table</param>
    /// <param name="updater">Update function</param>
    public void UpdateTableMetadata(string tableName, Func<TableMetadataEntry, TableMetadataEntry> updater)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(updater);
        
        lock (_lock)
        {
            if (_tableCache.TryGetValue(tableName, out var metadata))
            {
                var updated = updater(metadata);
                _tableCache[tableName] = updated;
                _isDirty = true;
            }
        }
    }

    /// <summary>
    /// Rewrites a table's persisted column definitions — the directory half of <c>ALTER TABLE … ADD/DROP/RENAME
    /// COLUMN</c>. The table's metadata entry is preserved (record count, data offset, …) and only its column count
    /// and the column block move. The caller is expected to have reconciled the rows already, so a reopen sees a
    /// schema that matches the data (issue #546 follow-up: single-file ALTER changed memory only).
    /// </summary>
    /// <param name="table">The live table, whose name identifies the entry.</param>
    /// <param name="columnDefinitions">The rebuilt column entries.</param>
    /// <param name="defaultValues">Declared default values per column, when known.</param>
    /// <param name="defaultExpressions">Declared default expressions per column, when known.</param>
    public void UpdateColumnDefinitions(
        ITable table,
        List<ColumnDefinitionEntry> columnDefinitions,
        IReadOnlyList<object?>? defaultValues,
        IReadOnlyList<string?>? defaultExpressions)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columnDefinitions);

        lock (_lock)
        {
            if (!_tableCache.TryGetValue(table.Name, out var metadata))
            {
                throw new InvalidOperationException($"Table '{table.Name}' is not registered in the table directory.");
            }

            metadata.ColumnDefsOffset = StoreColumnDefinitions(
                table, columnDefinitions, defaultValues, defaultExpressions);
            metadata.ColumnCount = (uint)columnDefinitions.Count;
            metadata.ModifiedTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            _tableCache[table.Name] = metadata;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Moves a table's directory entry to a new name — the directory half of <c>ALTER TABLE … RENAME TO</c>. The
    /// caller copies the name-keyed storage blocks; this only re-keys the metadata entry.
    /// </summary>
    /// <param name="oldName">Current table name.</param>
    /// <param name="newName">New table name.</param>
    public void RenameTable(string oldName, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldName);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        lock (_lock)
        {
            if (!_tableCache.TryGetValue(oldName, out var metadata))
            {
                throw new InvalidOperationException($"Table '{oldName}' is not registered in the table directory.");
            }

            if (_tableCache.ContainsKey(newName))
            {
                throw new InvalidOperationException($"Table '{newName}' already exists.");
            }

            _tableCache.Remove(oldName);

            var renamed = metadata;
            SetTableName(ref renamed, newName);
            renamed.TableId = GetTableId(newName);
            renamed.ModifiedTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            _tableCache[newName] = renamed;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Re-registers a table's directory entry captured before the table was replaced by a later
    /// <c>CREATE TABLE</c> of the same name inside one transaction (issue #1097); the storage rollback restores the
    /// entry's bytes, and this restores the in-memory view of them.
    /// </summary>
    /// <param name="tableName">The table name</param>
    /// <param name="metadata">The entry from <see cref="GetTableMetadata"/></param>
    internal void RestoreTableMetadata(string tableName, TableMetadataEntry metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_lock)
        {
            _tableCache[tableName] = metadata;
            _isDirty = true;
        }
    }

    /// <summary>
    /// Deletes a table from the directory.
    /// </summary>
    /// <param name="tableName">Name of the table to delete</param>
    /// <returns>True if table was deleted</returns>
    public bool DeleteTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        
        lock (_lock)
        {
            if (_tableCache.Remove(tableName))
            {
                _isDirty = true;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Gets column definitions for a table.
    /// </summary>
    /// <param name="tableName">Name of the table</param>
    /// <returns>List of column definitions</returns>
    public List<ColumnDefinitionEntry> GetColumnDefinitions(string tableName)
    {
        var persisted = GetColumnDefinitionsWithDefaults(tableName);
        var entries = new List<ColumnDefinitionEntry>(persisted.Count);
        foreach (var column in persisted)
        {
            entries.Add(column.Entry);
        }

        return entries;
    }

    /// <summary>
    /// Gets column definitions together with the declared default persisted in each column's variable tail.
    /// </summary>
    /// <param name="tableName">Name of the table.</param>
    /// <returns>One entry per column; a column without a persisted default reports <c>null</c> for both.</returns>
    public List<PersistedColumn> GetColumnDefinitionsWithDefaults(string tableName)
    {
        var metadata = GetTableMetadata(tableName);
        if (metadata == null || metadata.Value.ColumnDefsOffset == 0)
        {
            return [];
        }

        return LoadPersistedColumns(tableName, (int)metadata.Value.ColumnCount);
    }

    /// <summary>
    /// Gets index definitions for a table.
    /// </summary>
    /// <param name="tableName">Name of the table</param>
    /// <returns>List of index definitions</returns>
    public List<IndexDefinitionEntry> GetIndexDefinitions(string tableName)
    {
        var metadata = GetTableMetadata(tableName);
        if (metadata == null || metadata.Value.IndexDefsOffset == 0)
        {
            return new List<IndexDefinitionEntry>();
        }
        
        var totalIndexes = (int)(metadata.Value.HashIndexCount + metadata.Value.BTreeIndexCount);
        return LoadIndexDefinitions(tableName, totalIndexes);
    }

    /// <summary>
    /// Flushes table directory changes to disk.
    /// </summary>
    public void Flush()
    {
        if (!_isDirty) return;
        
        lock (_lock)
        {
            if (!_isDirty) return;
            
            SaveTableDirectory();
            _isDirty = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        
        try
        {
            Flush();
        }
        finally
        {
            _disposed = true;
        }
    }

    // ==================== PRIVATE HELPER METHODS ====================

    private void LoadTableDirectory()
    {
        try
        {
            // Read table directory block
            var blockData = _provider.ReadBlockAsync("sys:tabledir").GetAwaiter().GetResult();
            if (blockData == null || blockData.Length < TableDirectoryHeader.SIZE)
            {
                return; // Empty directory
            }

            var span = blockData.AsSpan();
            
            // Parse header
            var header = MemoryMarshal.Read<TableDirectoryHeader>(span);
            if (!header.IsValid)
            {
                return; // Invalid header
            }

            // Parse table entries
            var offset = TableDirectoryHeader.SIZE;
            for (var i = 0; i < (int)header.TableCount; i++)
            {
                if (offset + TableMetadataEntry.SIZE > span.Length)
                {
                    break; // Corrupted data
                }
                
                var entry = MemoryMarshal.Read<TableMetadataEntry>(span.Slice(offset, TableMetadataEntry.SIZE));
                var tableName = GetTableName(entry);
                
                if (!string.IsNullOrEmpty(tableName))
                {
                    _tableCache[tableName] = entry;
                }
                
                offset += TableMetadataEntry.SIZE;
            }
        }
        catch
        {
            // If loading fails, start with empty directory
            _tableCache.Clear();
        }
    }

    private void SaveTableDirectory()
    {
        var totalSize = TableDirectoryHeader.SIZE + (_tableCache.Count * TableMetadataEntry.SIZE);
        var buffer = ArrayPool<byte>.Shared.Rent(totalSize);
        
        try
        {
            var span = buffer.AsSpan(0, totalSize);
            span.Clear();
            
            // Write header
            var header = new TableDirectoryHeader
            {
                Magic = TableDirectoryHeader.MAGIC,
                Version = TableDirectoryHeader.CURRENT_VERSION,
                TableCount = (uint)_tableCache.Count
            };
            
            MemoryMarshal.Write(span, in header);
            
            // Write table entries
            var offset = TableDirectoryHeader.SIZE;
            foreach (var entry in _tableCache.Values)
            {
                MemoryMarshal.Write(span.Slice(offset, TableMetadataEntry.SIZE), in entry);
                offset += TableMetadataEntry.SIZE;
            }
            
            // Write to block
            _provider.WriteBlockAsync("sys:tabledir", span.ToArray()).GetAwaiter().GetResult();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ulong StoreColumnDefinitions(
        ITable table,
        List<ColumnDefinitionEntry> columns,
        IReadOnlyList<object?>? defaultValues,
        IReadOnlyList<string?>? defaultExpressions)
    {
        ArgumentNullException.ThrowIfNull(table);

        if (columns.Count == 0) return 0;

        var tableName = table.Name;

        // The declared default travels in the variable tail the format already reserves after each fixed entry — and so
        // do the column's CHECK expression and locale name (see ColumnSchemaTailCodec). Nothing is added to the fixed
        // entry, so a file written by an older engine is still read column-for-column exactly as before.
        var payloads = new byte[columns.Count][];
        var tails = new byte[columns.Count][];
        var totalSize = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            var value = defaultValues is not null && i < defaultValues.Count ? defaultValues[i] : null;
            var expression = defaultExpressions is not null && i < defaultExpressions.Count ? defaultExpressions[i] : null;
            payloads[i] = ColumnDefaultCodec.Encode(value, expression);

            var checkExpression = i < table.ColumnCheckExpressions.Count ? table.ColumnCheckExpressions[i] : null;
            var localeName = i < table.ColumnLocaleNames.Count ? table.ColumnLocaleNames[i] : null;
            tails[i] = ColumnSchemaTailCodec.Encode(checkExpression, localeName);

            totalSize += ColumnDefinitionEntry.FIXED_SIZE;
            totalSize += payloads[i].Length;
            totalSize += tails[i].Length;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(totalSize);
        try
        {
            var span = buffer.AsSpan(0, totalSize);
            span.Clear();
            var offset = 0;

            for (int i = 0; i < columns.Count; i++)
            {
                var col = columns[i];
                col.DefaultValueLength = (uint)payloads[i].Length;
                col.CheckLength = (uint)tails[i].Length;

                // Write fixed part
                MemoryMarshal.Write(span.Slice(offset, ColumnDefinitionEntry.FIXED_SIZE), in col);
                offset += ColumnDefinitionEntry.FIXED_SIZE;

                // Default payload first (an older reader decodes exactly these bytes), then the schema extras.
                payloads[i].CopyTo(span[offset..]);
                offset += payloads[i].Length;
                tails[i].CopyTo(span[offset..]);
                offset += tails[i].Length;
            }

            // Store in block
            var blockName = BlockNames.Table(tableName, "columns");
            _provider.WriteBlockAsync(blockName, span.ToArray()).GetAwaiter().GetResult();

            var metadata = _provider.GetBlockMetadata(blockName);
            if (metadata is null || metadata.Offset < 0)
            {
                throw new InvalidOperationException($"Failed to resolve persisted block offset for '{blockName}'.");
            }

            return checked((ulong)metadata.Offset);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ulong StoreIndexDefinitions(string tableName, List<IndexDefinitionEntry> indexes)
    {
        if (indexes.Count == 0) return 0;

        var indexEntrySize = Marshal.SizeOf<IndexDefinitionEntry>();
        var totalSize = indexes.Count * indexEntrySize;
        var buffer = ArrayPool<byte>.Shared.Rent(totalSize);
        
        try
        {
            var span = buffer.AsSpan(0, totalSize);
            var offset = 0;
            
            foreach (var index in indexes)
            {
                MemoryMarshal.Write(span.Slice(offset, indexEntrySize), in index);
                offset += indexEntrySize;
            }
            
            // Store in block
            var blockName = BlockNames.Table(tableName, "indexes");
            _provider.WriteBlockAsync(blockName, span.ToArray()).GetAwaiter().GetResult();

            var metadata = _provider.GetBlockMetadata(blockName);
            if (metadata is null || metadata.Offset < 0)
            {
                throw new InvalidOperationException($"Failed to resolve persisted block offset for '{blockName}'.");
            }

            return checked((ulong)metadata.Offset);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private List<PersistedColumn> LoadPersistedColumns(string tableName, int count)
    {
        if (count <= 0)
        {
            return [];
        }

        try
        {
            // Read column definitions from storage block
            var blockName = BlockNames.Table(tableName, "columns");
            var blockData = _provider.ReadBlockAsync(blockName).GetAwaiter().GetResult();

            if (blockData == null || blockData.Length == 0)
            {
                return [];
            }

            var columns = new List<PersistedColumn>(count);
            var span = blockData.AsSpan();
            var offset = 0;

            // Read column definition entries plus the declared default in each variable tail.
            for (int i = 0; i < count; i++)
            {
                if (offset + ColumnDefinitionEntry.FIXED_SIZE > span.Length)
                {
                    break; // Corrupted or incomplete data
                }

                var column = MemoryMarshal.Read<ColumnDefinitionEntry>(span.Slice(offset, ColumnDefinitionEntry.FIXED_SIZE));
                offset += ColumnDefinitionEntry.FIXED_SIZE;

                int defaultLength = (int)Math.Min(column.DefaultValueLength, (uint)Math.Max(0, span.Length - offset));
                ColumnDefaultCodec.Decode(span.Slice(offset, defaultLength), out var defaultValue, out var defaultExpression);
                offset += defaultLength;

                // The schema extras — a column CHECK and a LOCALE collation's culture — follow the default in the tail
                // this format has always reserved. A file written before them has a zero length and reports neither.
                int tailLength = (int)Math.Min(column.CheckLength, (uint)Math.Max(0, span.Length - offset));
                ColumnSchemaTailCodec.Decode(span.Slice(offset, tailLength), out var checkExpression, out var localeName);
                offset += tailLength;

                columns.Add(new PersistedColumn(column, defaultValue, defaultExpression, checkExpression, localeName));
            }

            return columns;
        }
        catch
        {
            // If loading fails, return empty list
            return [];
        }
    }

    private List<IndexDefinitionEntry> LoadIndexDefinitions(string tableName, int count)
    {
        if (count <= 0)
        {
            return new List<IndexDefinitionEntry>();
        }
        
        try
        {
            // Read index definitions from storage block
            var blockName = BlockNames.Table(tableName, "indexes");
            var blockData = _provider.ReadBlockAsync(blockName).GetAwaiter().GetResult();
            
            if (blockData == null || blockData.Length == 0)
            {
                return new List<IndexDefinitionEntry>();
            }

            var indexEntrySize = Marshal.SizeOf<IndexDefinitionEntry>();
            var indexes = new List<IndexDefinitionEntry>(count);
            var span = blockData.AsSpan();
            var offset = 0;
            
            // Read index definition entries
            for (int i = 0; i < count; i++)
            {
                if (offset + indexEntrySize > span.Length)
                {
                    break; // Corrupted or incomplete data
                }
                
                var index = MemoryMarshal.Read<IndexDefinitionEntry>(span.Slice(offset, indexEntrySize));
                indexes.Add(index);
                offset += indexEntrySize;
            }
            
            return indexes;
        }
        catch
        {
            // If loading fails, return empty list
            return new List<IndexDefinitionEntry>();
        }
    }

    private static uint GetTableId(string tableName)
    {
        // Simple hash for table ID
        return (uint)tableName.GetHashCode(StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe void SetTableName(ref TableMetadataEntry entry, string name)
    {
        if (name.Length > TableMetadataEntry.MAX_TABLE_NAME_LENGTH)
        {
            throw new ArgumentException($"Table name too long: {name.Length} > {TableMetadataEntry.MAX_TABLE_NAME_LENGTH}");
        }
        
        var nameBytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* ptr = entry.TableName)
        {
            var span = new Span<byte>(ptr, TableMetadataEntry.MAX_TABLE_NAME_LENGTH + 1);
            span.Clear();
            nameBytes.CopyTo(span);
        }
    }

    private static unsafe string GetTableName(TableMetadataEntry entry)
    {
        var span = new ReadOnlySpan<byte>(entry.TableName, TableMetadataEntry.MAX_TABLE_NAME_LENGTH + 1);
        var nullIndex = span.IndexOf((byte)0);
        if (nullIndex >= 0)
            span = span[..nullIndex];
        
        return Encoding.UTF8.GetString(span);
    }
}

