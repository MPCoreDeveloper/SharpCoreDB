// <copyright file="VectorRowChangeNotifier.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Interfaces;

/// <summary>
/// The one place a write path reports a row change to the live vector index (issue #963), shared by both storage
/// layouts so <c>Table</c> and <c>SingleFileTable</c> cannot drift apart.
/// <para>
/// The engine names no vector-search type: the report goes out through the default interface members
/// <see cref="IVectorQueryOptimizer.OnRowChanged"/> / <see cref="IVectorQueryOptimizer.OnRowRemoved"/>, and an optimizer
/// that predates them hears nothing (and its index goes stale, as it always did). Every call is best-effort — a failure
/// to maintain derived data never fails a write that is already durable — and the implementation drops an index it cannot
/// maintain, so the next query scans instead of answering from a graph that has fallen behind.
/// </para>
/// </summary>
internal static class VectorRowChangeNotifier
{
    /// <summary>
    /// The columns a table declared a vector index on, read out of its persisted definitions (issue #963): the ones whose
    /// value a row change has to carry to the optimizer.
    /// </summary>
    /// <param name="definitions">The table's registered index definitions.</param>
    /// <returns>The indexed column names; empty when the table declares no vector index.</returns>
    internal static string[] VectorIndexColumns(IReadOnlyList<PersistedIndexDto> definitions)
    {
        List<string>? columns = null;
        for (int i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            if (definition.Kind == PersistedIndexDto.VectorKind &&
                definition.Columns is { Count: > 0 } declared &&
                !string.IsNullOrWhiteSpace(declared[0]))
            {
                (columns ??= []).Add(declared[0]);
            }
        }

        return columns is null ? [] : [.. columns];
    }

    /// <summary>
    /// Whether a statement's SET list moves a vector-indexed column: an update that leaves every indexed vector alone
    /// needs no notification — the row's id and vector are unchanged.
    /// </summary>
    /// <param name="columns">The vector-indexed columns.</param>
    /// <param name="updates">The statement's assignments.</param>
    /// <returns><see langword="true"/> when at least one vector-indexed column is assigned.</returns>
    internal static bool Touches(string[] columns, IDictionary<string, object> updates)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            if (updates.ContainsKey(columns[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the row's key — the primary-key value — out of a row (issue #963).
    /// </summary>
    /// <param name="table">The table the row belongs to.</param>
    /// <param name="row">The row.</param>
    /// <returns>The key value, or <see langword="null"/> when the table or the row has none.</returns>
    internal static object? RowKeyOf(ITable table, Dictionary<string, object> row)
    {
        int keyIndex = table.PrimaryKeyIndex;
        if (keyIndex < 0 || keyIndex >= table.Columns.Count)
        {
            return null;
        }

        return row.TryGetValue(table.Columns[keyIndex], out var key) ? key : null;
    }

    /// <summary>
    /// Reports a row that was just made durable — inserted, or updated to a new image (issue #963).
    /// </summary>
    /// <param name="optimizer">The optimizer the table reports to, or <see langword="null"/>.</param>
    /// <param name="table">The table the row belongs to.</param>
    /// <param name="columns">The vector-indexed columns of the table.</param>
    /// <param name="row">The row as it now stands.</param>
    internal static void RowChanged(
        IVectorQueryOptimizer? optimizer,
        ITable table,
        string[] columns,
        Dictionary<string, object> row)
    {
        if (optimizer is null || columns.Length == 0)
        {
            return;
        }

        object? key = RowKeyOf(table, row);
        for (int i = 0; i < columns.Length; i++)
        {
            row.TryGetValue(columns[i], out var vector);
            BestEffort(() => optimizer.OnRowChanged(table, table.Name, key, vector));
        }
    }

    /// <summary>
    /// Reports a row that was just deleted (issue #963), so the index stops answering with it.
    /// </summary>
    /// <param name="optimizer">The optimizer the table reports to, or <see langword="null"/>.</param>
    /// <param name="table">The table the row belonged to.</param>
    /// <param name="columns">The vector-indexed columns of the table.</param>
    /// <param name="row">The deleted row as it was before the delete.</param>
    internal static void RowRemoved(
        IVectorQueryOptimizer? optimizer,
        ITable table,
        string[] columns,
        Dictionary<string, object> row)
    {
        if (optimizer is null || columns.Length == 0)
        {
            return;
        }

        object? key = RowKeyOf(table, row);
        BestEffort(() => optimizer.OnRowRemoved(table, table.Name, key));
    }

    /// <summary>
    /// Runs one optimizer notification inside the best-effort envelope (constitution I): a vector index is derived data,
    /// so a failure to maintain it must never surface as a failed write.
    /// </summary>
    /// <param name="notify">The call to make.</param>
    internal static void BestEffort(Action notify)
    {
        try
        {
            notify();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The write already succeeded and stays succeeded; the optimizer drops an index it cannot maintain.
        }
    }
}
