// <copyright file="Table.VectorIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Interfaces;

/// <summary>
/// The write-time half of the vector index: every row this table makes durable is reported to the live index, so an
/// optimised <c>ORDER BY vec_distance_* LIMIT k</c> answers the table as it is now (issue #963).
/// <para>
/// The engine holds no reference to the vector-search assembly: the report goes out through
/// <see cref="IVectorQueryOptimizer.OnRowChanged"/> / <see cref="IVectorQueryOptimizer.OnRowRemoved"/>, which are
/// default interface members, and an optimizer that predates them simply hears nothing. The call is post-commit and
/// best-effort — a failure never fails the write — and an index that cannot apply the change drops itself, so the next
/// query scans instead of answering from a graph that has fallen behind.
/// </para>
/// <para>
/// Only a table with a declared vector index pays anything: the columns come from the table's own index definitions
/// (cached, one null check on every other table's write path).
/// </para>
/// </summary>
public partial class Table
{
    /// <summary>
    /// Gets or sets the vector query optimizer this table reports row changes to (issue #963), or <see langword="null"/>
    /// when no optimizer drives this table. Attached by the SQL parser, which is what created the index in the first
    /// place.
    /// </summary>
    public IVectorQueryOptimizer? VectorQueryOptimizer { get; set; }

    /// <summary>The cached vector-indexed column names, or <see langword="null"/> when they must be read again.</summary>
    private string[]? _vectorIndexColumnCache;

    /// <summary>
    /// The columns this table declared a vector index on (issue #963) — the ones whose value a row change has to carry
    /// to the optimizer. Cached, and invalidated when the definitions change.
    /// </summary>
    /// <returns>The indexed column names; empty when the table declares no vector index.</returns>
    private string[] VectorIndexColumns()
    {
        if (_vectorIndexColumnCache is { } cached)
        {
            return cached;
        }

        List<string>? columns = null;
        foreach (var definition in registeredIndexDefinitions)
        {
            if (definition.Kind == PersistedIndexDto.VectorKind &&
                definition.Columns is { Count: > 0 } declared &&
                !string.IsNullOrWhiteSpace(declared[0]))
            {
                (columns ??= []).Add(declared[0]);
            }
        }

        return _vectorIndexColumnCache = columns is null ? [] : [.. columns];
    }

    /// <summary>Forgets the cached vector-indexed columns after a definition was registered or removed (issue #963).</summary>
    private void InvalidateVectorIndexColumns() => _vectorIndexColumnCache = null;

    /// <summary>
    /// Reports a row this table just made durable to the live vector index (issue #963): one call per vector-indexed
    /// column, carrying the row's key and that column's value.
    /// </summary>
    /// <param name="row">The row as it now stands — after the insert or update.</param>
    private void NotifyVectorRowChanged(Dictionary<string, object> row)
    {
        if (VectorQueryOptimizer is not { } optimizer)
        {
            return;
        }

        string[] columns = VectorIndexColumns();
        if (columns.Length == 0)
        {
            return;
        }

        object? key = RowKeyOf(row);
        foreach (var column in columns)
        {
            row.TryGetValue(column, out var vector);
            ReportToOptimizer(() => optimizer.OnRowChanged(this, Name, key, vector));
        }
    }

    /// <summary>
    /// Reports a row this table just deleted to the live vector index (issue #963), so the index stops answering with it.
    /// </summary>
    /// <param name="row">The deleted row as it was before the delete.</param>
    private void NotifyVectorRowRemoved(Dictionary<string, object> row)
    {
        if (VectorQueryOptimizer is not { } optimizer || VectorIndexColumns().Length == 0)
        {
            return;
        }

        object? key = RowKeyOf(row);
        ReportToOptimizer(() => optimizer.OnRowRemoved(this, Name, key));
    }

    /// <summary>
    /// Reports a row of a column-ordered batch (the array shape the SQL batch INSERT path uses) to the live vector index
    /// (issue #963).
    /// </summary>
    /// <param name="row">The row as it now stands, in table column order.</param>
    private void NotifyVectorRowChanged(object?[] row)
    {
        if (VectorQueryOptimizer is not { } optimizer)
        {
            return;
        }

        string[] columns = VectorIndexColumns();
        if (columns.Length == 0)
        {
            return;
        }

        object? key = PrimaryKeyIndex >= 0 && PrimaryKeyIndex < row.Length ? row[PrimaryKeyIndex] : null;
        foreach (var column in columns)
        {
            int ordinal = Columns.FindIndex(candidate =>
                string.Equals(candidate, column, StringComparison.OrdinalIgnoreCase));
            object? vector = ordinal >= 0 && ordinal < row.Length ? row[ordinal] : null;
            ReportToOptimizer(() => optimizer.OnRowChanged(this, Name, key, vector));
        }
    }

    /// <summary>
    /// Reports every row of a column-ordered batch (the array shape the SQL batch INSERT path uses) to the live vector
    /// index (issue #963).
    /// </summary>
    /// <param name="rows">The inserted rows, in table column order.</param>
    private void NotifyVectorRowsChanged(object?[][] rows)
    {
        if (VectorQueryOptimizer is null || VectorIndexColumns().Length == 0)
        {
            return;
        }

        for (int i = 0; i < rows.Length; i++)
        {
            NotifyVectorRowChanged(rows[i]);
        }
    }

    /// <summary>
    /// Reports every row of a dictionary-shaped batch insert to the live vector index (issue #963).
    /// </summary>
    /// <param name="rows">The inserted rows.</param>
    private void NotifyVectorRowsChanged(List<Dictionary<string, object>> rows)
    {
        if (VectorQueryOptimizer is null || VectorIndexColumns().Length == 0)
        {
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            NotifyVectorRowChanged(rows[i]);
        }
    }

    /// <summary>
    /// Whether a statement's SET list moves a vector-indexed column (issue #963). An update that leaves every indexed
    /// vector alone needs no notification — the row's id and vector are unchanged — which is what keeps the write path of
    /// every other table free of vector work.
    /// </summary>
    /// <param name="updates">The statement's assignments.</param>
    /// <returns><see langword="true"/> when at least one vector-indexed column is assigned.</returns>
    private bool TouchesVectorIndexedColumn(UpdateSet updates)
    {
        string[] columns = VectorIndexColumns();
        if (columns.Length == 0)
        {
            return false;
        }

        foreach (var column in columns)
        {
            if (updates.ContainsKey(column))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a single-column batch update moves a vector-indexed column (issue #963).
    /// </summary>
    /// <param name="columnName">The column the batch assigns.</param>
    /// <returns><see langword="true"/> when that column carries a declared vector index.</returns>
    private bool TouchesVectorIndexedColumn(string columnName)
    {
        string[] columns = VectorIndexColumns();
        for (int i = 0; i < columns.Length; i++)
        {
            if (string.Equals(columns[i], columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a dictionary-shaped SET list moves a vector-indexed column (issue #963).
    /// </summary>
    /// <param name="updates">The statement's assignments.</param>
    /// <returns><see langword="true"/> when at least one vector-indexed column is assigned.</returns>
    private bool TouchesVectorIndexedColumn(Dictionary<string, object> updates)
    {
        string[] columns = VectorIndexColumns();
        if (columns.Length == 0)
        {
            return false;
        }

        foreach (var column in columns)
        {
            if (updates.ContainsKey(column))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reports a deleted row named by its key only (a key-only delete path that never read the row) to the live vector
    /// index (issue #963).
    /// </summary>
    /// <param name="rowKey">The key of the deleted row.</param>
    private void NotifyVectorRowRemoved(object? rowKey)
    {
        if (VectorQueryOptimizer is not { } optimizer || VectorIndexColumns().Length == 0)
        {
            return;
        }

        ReportToOptimizer(() => optimizer.OnRowRemoved(this, Name, rowKey));
    }

    /// <summary>
    /// Reads the row's key — the primary-key value — out of a row (issue #963).
    /// </summary>
    /// <param name="row">The row.</param>
    /// <returns>The key value, or <see langword="null"/> when the table or the row has none.</returns>
    private object? RowKeyOf(Dictionary<string, object> row)
    {
        if (PrimaryKeyIndex < 0 || PrimaryKeyIndex >= Columns.Count)
        {
            return null;
        }

        return row.TryGetValue(Columns[PrimaryKeyIndex], out var key) ? key : null;
    }

    /// <summary>
    /// Runs one optimizer notification inside the best-effort envelope (issue #963, constitution I): a vector index is
    /// derived data, so a failure to maintain it must never surface as a failed write.
    /// </summary>
    /// <param name="notify">The call to make.</param>
    private static void ReportToOptimizer(Action notify)
    {
        try
        {
            notify();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A write that already succeeded stays succeeded; the optimizer drops an index it cannot maintain.
        }
    }
}
