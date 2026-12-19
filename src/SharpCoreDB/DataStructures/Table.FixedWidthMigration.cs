// <copyright file="Table.FixedWidthMigration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Storage.Hybrid;

/// <summary>
/// B5: 1.x → 2.0 record-format migration. Converts a legacy table (variable-length records) to the
/// fixed-width record layout (out-of-line overflow arena): current rows are re-read through the
/// legacy codec, re-serialized as fixed-width records (variable values move into a fresh overflow
/// arena), and the primary-key / hash indexes are rebuilt on the new record positions. Page-based
/// tables are converted to Columnar storage in-process first.
/// </summary>
public partial class Table
{
    /// <summary>
    /// Migrates this table from the legacy variable-length record format to the fixed-width record
    /// layout. Returns the number of rows migrated (0 when the table is already fixed-width).
    /// Requires a writable table; page-based tables are converted to Columnar storage first.
    /// </summary>
    public int MigrateToFixedWidth()
    {
        if (isReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate a read-only table to the fixed-width record layout.");
        }

        rwLock.EnterWriteLock();
        try
        {
            if (_fixedWidthRecords)
            {
                return 0; // already in the target format
            }

            List<Dictionary<string, object>> rows;

            if (StorageMode == StorageMode.PageBased)
            {
                // PageBased → Columnar conversion happens first (in-process). ScanPageBasedTable
                // resolves the current rows without relying on the PK index.
                rows = Select();
                ConvertToColumnarInPlace();
            }
            else
            {
                if (StorageMode != StorageMode.Columnar)
                {
                    throw new NotSupportedException(
                        $"Storage mode '{StorageMode}' cannot be migrated to the fixed-width record layout.");
                }

                // B5 safety net: a table created with the fixed-width flag BEFORE the record format
                // was persisted in metadata (B1–B4) is unmarked but already stores fixed-width
                // records. Re-reading it as legacy would corrupt it, so adopt the format when the
                // on-disk records provably match the fixed-width layout (constant length + variable
                // slots resolve in the arena). Legacy records with fixed-size-only columns are
                // byte-identical to fixed-width, so adopting is also correct for them.
                if (RecordsMatchFixedWidthLayout())
                {
                    _fixedWidthRecords = true;
                    return 0;
                }

                // Rebuild the PK index with the LEGACY codec so Select() filters stale versions
                // correctly (the index may be empty right after metadata load).
                if (PrimaryKeyIndex >= 0)
                {
                    RebuildPrimaryKeyIndexFromDisk();
                }

                rows = Select();
            }

            // Switch the serializer to the fixed-width codec and start with a fresh arena.
            var arenaPath = System.IO.Path.ChangeExtension(DataFile, ".ovf");
            if (File.Exists(arenaPath))
            {
                File.Delete(arenaPath);
            }

            _overflowArena = null;
            _fixedWidthLayout = null;
            _fixedWidthRecords = true;

            // 4. Re-serialize every row as a fixed-width record (variable values → fresh arena).
            var records = new List<byte[]>(rows.Count);
            foreach (var row in rows)
            {
                records.Add(SerializeRowFixedWidth(row));
            }

            // 5. Write the new records to a temp file and swap it in atomically (the same pattern
            //    as AppendOnlyEngine.CompactTable, so encryption handling is identical).
            var tempPath = DataFile + ".fwmig.tmp";
            WriteMigratedRecordsAndSwap(tempPath, records);

            // 6. Rebuild the indexes against the new fixed-width records (DeserializeRow dispatches
            //    to the fixed-width codec now) and fix the cached row count.
            RebuildPrimaryKeyIndex();
            foreach (var col in loadedIndexes.ToList())
            {
                RebuildHashIndex(col);
            }

            Interlocked.Exchange(ref _cachedRowCount, rows.Count);

            return rows.Count;
        }
        finally
        {
            rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Whether an <c>ALTER TABLE ADD/DROP COLUMN</c> has to rewrite the stored records: both record formats of
    /// columnar storage are positional (a fixed-width record by slot, a variable-width one value after value).
    /// </summary>
    internal bool RecordsFollowColumnSet => _fixedWidthRecords || StorageMode == StorageMode.Columnar;

    /// <summary>
    /// The rows to carry across a schema change: every current row, with the hidden <c>_rowid</c> of a keyless
    /// table kept so the rewrite does not hand out new ones.
    /// </summary>
    internal List<Dictionary<string, object>> ReadRowsForSchemaChange() =>
        SelectInternal(null, null, true, false, includeInternalRowId: true);

    /// <summary>
    /// Rewrites every stored record after a schema change (<c>ALTER TABLE ADD/DROP COLUMN</c>) so the file
    /// matches the table's current column set.
    /// <para>
    /// The records are positional: a record written for two columns cannot be decoded once the table has three.
    /// For the fixed-width layout the decoder threw <c>IndexOutOfRangeException</c> on the next read (measured
    /// 2026-12-03); for the variable-width records of a keyless table it threw "Data truncated during
    /// deserialization", and the next INSERT failed too. The caller passes the rows it read <em>before</em>
    /// mutating the schema, because they can no longer be read afterwards. The records are written in the
    /// table's own format to a temp file and swapped in atomically, the same pattern as
    /// <see cref="MigrateToFixedWidth"/>, and every index is rebuilt over the new record positions.
    /// </para>
    /// </summary>
    /// <param name="rowsBeforeSchemaChange">Rows read with the pre-change layout.</param>
    internal void RewriteRecordsForSchemaChange(List<Dictionary<string, object>> rowsBeforeSchemaChange)
    {
        ArgumentNullException.ThrowIfNull(rowsBeforeSchemaChange);

        rwLock.EnterWriteLock();
        try
        {
            // A column added by the ALTER has no value in the rows read before it. SQLite fills the declared
            // DEFAULT, and NULL when there is none — not the type's zero value an INSERT would use — so this
            // resolves the added column itself rather than reusing the insert resolver.
            for (int columnIndex = 0; columnIndex < Columns.Count; columnIndex++)
            {
                var column = Columns[columnIndex];
                var value = ResolveAddedColumnValue(columnIndex);
                foreach (var row in rowsBeforeSchemaChange)
                {
                    if (!row.ContainsKey(column))
                    {
                        row[column] = value;
                    }
                }
            }

            _fixedWidthLayout = null;

            var records = new List<byte[]>(rowsBeforeSchemaChange.Count);
            foreach (var row in rowsBeforeSchemaChange)
            {
                records.Add(SerializeRowExact(row));
            }

            WriteMigratedRecordsAndSwap(DataFile + ".alter.tmp", records);

            Interlocked.Exchange(ref _cachedRowCount, rowsBeforeSchemaChange.Count);

            // Every record moved, so the primary key and the hash indexes point at old positions. Only the
            // primary key was rebuilt.
            RebuildAllIndexesFromFile();
        }
        finally
        {
            rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// The value an <c>ALTER TABLE … ADD COLUMN</c> gives the rows that already exist: an auto value, else the
    /// declared <c>DEFAULT</c> (expression or constant, coerced to the column's type), else NULL — SQLite's rule.
    /// </summary>
    /// <param name="columnIndex">The added column's ordinal.</param>
    /// <returns>The value for an existing row.</returns>
    private object ResolveAddedColumnValue(int columnIndex)
    {
        if (columnIndex < IsAuto.Count && IsAuto[columnIndex])
        {
            return GenerateAutoValue(ColumnTypes[columnIndex], columnIndex);
        }

        if (columnIndex < DefaultExpressions.Count && DefaultExpressions[columnIndex] is { } expression)
        {
            return TypeConverter.CoerceToType(
                TypeConverter.EvaluateDefaultExpression(expression, ColumnTypes[columnIndex]),
                ColumnTypes[columnIndex]);
        }

        if (columnIndex < DefaultValues.Count && DefaultValues[columnIndex] is { } declared)
        {
            return TypeConverter.CoerceToType(declared, ColumnTypes[columnIndex]);
        }

        return DBNull.Value;
    }

    /// <summary>
    /// Writes the migrated fixed-width records to <paramref name="tempPath"/> and atomically swaps
    /// it over <see cref="DataFile"/>. Any leftover temp file from an earlier failed migration is
    /// removed first; on failure the temp file is cleaned up and the exception re-thrown.
    /// </summary>
    private void WriteMigratedRecordsAndSwap(string tempPath, List<byte[]> records)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            if (records.Count > 0)
            {
                storage.AppendBytesMultiple(tempPath, records);

                // ✅ Buffered append mode: the swap below moves the temp file over the data file, so the
                // migrated records must be on disk first (a buffered append would leave the temp file
                // missing and flush into the moved-away path later).
                storage.FlushPendingAppends();
            }
            else
            {
                File.WriteAllBytes(tempPath, Array.Empty<byte>());
            }

            File.Delete(DataFile);
            File.Move(tempPath, DataFile);

            // The data file was REPLACED: cached handles still read the old, deleted file (which can
            // answer "no magic header" for a file that now has one), so they must be dropped here.
            storage.InvalidateFileHandles(DataFile);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            }

            throw;
        }
    }

    /// <summary>
    /// Plan §8c: raises this table's inline capacity in place — the upgrade path for data written under a lower
    /// capacity, and the deliberate sibling of <see cref="MigrateToFixedWidth"/>: read every row through the
    /// <b>old</b> layout, drop the arena, re-serialise under the new capacity, swap the data file atomically and
    /// rebuild the indexes. Returns the number of rows rewritten; <c>0</c> when the table is not fixed-width, is not
    /// Columnar, or is already at or above <paramref name="newCapacity"/> — so a caller can treat 0 as "nothing to do"
    /// and does not need to probe the layout itself.
    /// <para>
    /// <b>One-way by design.</b> Only an *increase* rewrites anything, so a config asking for a lower capacity — or
    /// for the historical 0 — never re-layouts a database behind the caller's back. The read path is unaffected
    /// either way: a reopened table always decodes with the capacity stored in its metadata.
    /// </para>
    /// </summary>
    public int MigrateToInlineCapacity(int newCapacity)
    {
        if (isReadOnly)
        {
            throw new InvalidOperationException("Cannot migrate a read-only table's inline capacity.");
        }

        newCapacity = Math.Max(0, newCapacity);

        rwLock.EnterWriteLock();
        try
        {
            if (!_fixedWidthRecords || newCapacity <= _fixedWidthInlineValueBytes || StorageMode != StorageMode.Columnar)
            {
                return 0;
            }

            // 1. Read every row through the OLD layout — the old codec and the old arena are still the active ones
            //    here, which is the whole reason this rewrite happens in this order. The PK index is rebuilt from disk
            //    first because it may be empty right after metadata load.
            if (PrimaryKeyIndex >= 0)
            {
                RebuildPrimaryKeyIndexFromDisk();
            }

            var rows = Select();

            // 2. Switch the layout and start a fresh arena. Every block in the old arena is referenced only by the
            //    records being replaced, and those are in memory by now. The deleted file's cached handles are dropped
            //    too: it is about to be recreated, and a stale handle would read the replaced file.
            var arenaPath = System.IO.Path.ChangeExtension(DataFile, ".ovf");
            if (File.Exists(arenaPath))
            {
                File.Delete(arenaPath);
                storage?.InvalidateFileHandles(arenaPath);
            }

            _overflowArena = null;
            FixedWidthInlineValueBytes = newCapacity; // the setter clears the cached layout

            // 3. Re-serialise through the new layout, then swap and rebuild exactly as the format migration does.
            var records = new List<byte[]>(rows.Count);
            foreach (var row in rows)
            {
                records.Add(SerializeRowFixedWidth(row));
            }

            WriteMigratedRecordsAndSwap(DataFile + ".inlmig.tmp", records);

            RebuildPrimaryKeyIndex();
            foreach (var col in loadedIndexes.ToList())
            {
                RebuildHashIndex(col);
            }

            Interlocked.Exchange(ref _cachedRowCount, rows.Count);

            return rows.Count;
        }
        finally
        {
            rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Converts this table from page-based to columnar (append-only) storage in place: the
    /// page-based engine and its <c>.pages</c> files are dropped, <see cref="StorageMode"/> is set
    /// to Columnar and <see cref="DataFile"/> switches to the <c>.dat</c> convention. The rows
    /// themselves are written by the caller (the fixed-width rewrite).
    /// </summary>
    private void ConvertToColumnarInPlace()
    {
        // Dispose + drop the page-based engine (it owns the .pages files and their handles).
        DisposeStorageEngine();

        var pagesPath = DataFile;
        var directory = System.IO.Path.GetDirectoryName(pagesPath) ?? ".";
        var baseName = System.IO.Path.GetFileNameWithoutExtension(pagesPath);

        // The engine stores pages in table_{stableId}.pages (deterministic FNV-1a of the upper-cased
        // table name) — the {name}.pages DDL file is just an empty placeholder.
        uint stableTableId = ComputeStableTableId(Name);
        foreach (var file in Directory.EnumerateFiles(directory, "*.pages"))
        {
            var fileName = System.IO.Path.GetFileName(file);
            if (string.Equals(fileName, baseName + ".pages", System.StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, $"table_{stableTableId}.pages", System.StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(file); } catch { /* best-effort cleanup */ }
            }
        }

        StorageMode = StorageMode.Columnar;
        DataFile = System.IO.Path.ChangeExtension(pagesPath, ".dat");
    }

    /// <summary>
    /// Deterministic FNV-1a table id used by the page-based engine's file naming
    /// (<c>table_{id}.pages</c>). Mirrors <c>PageBasedEngine.ComputeStableTableId</c>.
    /// </summary>
    private static uint ComputeStableTableId(string tableName)
    {
        const uint fnvOffset = 2166136261;
        const uint fnvPrime = 16777619;

        uint hash = fnvOffset;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(tableName.ToUpperInvariant()))
        {
            hash ^= b;
            hash *= fnvPrime;
        }

        return hash;
    }

    /// <summary>
    /// Probes the on-disk records to determine whether they already use the fixed-width layout.
    /// Returns true when every record has exactly <see cref="FixedWidthRecordLayout.FixedSize"/>
    /// bytes AND every non-NULL variable slot resolves to a block in the overflow arena. Legacy
    /// records (variable-length strings/blobs) fail the length or the arena-resolution check, so
    /// they never match; fixed-size-only legacy records are byte-identical and safely adopt.
    /// </summary>
    private bool RecordsMatchFixedWidthLayout()
    {
        var layout = GetFixedWidthLayout();
        var arena = GetOverflowArena();
        var engine = GetOrCreateStorageEngine();
        bool any = false;

        foreach (var (_, data) in engine.GetAllRecords(Name))
        {
            any = true;
            if (data is not { Length: var len } || len != layout.FixedSize)
            {
                return false;
            }

            for (int i = 0; i < layout.ColumnCount; i++)
            {
                if (!layout.IsVariable[i])
                {
                    continue;
                }

                var slot = layout.Offsets[i];
                if (slot + 5 > data.Length)
                {
                    return false;
                }

                if (data[slot] == 0)
                {
                    continue; // NULL slot — valid in either format
                }

                if (data[slot] == 2)
                {
                    continue; // §4b inline payload — no arena block to validate
                }

                // The slot must be an arena offset, not a legacy string-length prefix.
                var offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(slot + 1, 4));
                if (arena.Read(offset) is null)
                {
                    return false;
                }
            }
        }

        return any; // true only when at least one record exists and all records match
    }
}
