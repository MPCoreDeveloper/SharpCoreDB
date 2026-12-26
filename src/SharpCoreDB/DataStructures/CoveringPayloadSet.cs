// <copyright file="CoveringPayloadSet.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// An engine index that can carry covering-index payloads (issue #932): the hash index and the B-tree. One payload per
/// declared index on the index's key column that lists <c>INCLUDE</c> columns; an index without one is empty and every
/// call is a no-op.
/// </summary>
internal interface ICoveringIndex
{
    /// <summary>Gets whether this index carries at least one covering payload.</summary>
    bool HasCoveringPayload { get; }

    /// <summary>Registers the payload of one declared covering index.</summary>
    /// <param name="payload">The payload to carry beside this index's entries.</param>
    void RegisterCoveringPayload(CoveringPayload payload);

    /// <summary>Captures — or refreshes — the payload of one row at its storage position.</summary>
    /// <param name="row">The row being indexed.</param>
    /// <param name="position">The row's storage position.</param>
    void AddCoveringPayload(Dictionary<string, object> row, long position);

    /// <summary>Drops the payload entry of one position (the row was deleted or superseded).</summary>
    /// <param name="position">The row's storage position.</param>
    void DropCoveringPayload(long position);

    /// <summary>Drops every payload entry (the index was cleared, rebuilt or removed).</summary>
    void ClearCoveringPayloads();

    /// <summary>
    /// Builds the rows of a covered read from this index's payload.
    /// </summary>
    /// <param name="positions">The positions the index returned, in index order.</param>
    /// <param name="requiredColumns">The columns the statement asks for.</param>
    /// <param name="rows">The answered rows when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when a payload covered the projection and every position had an entry.</returns>
    bool TryGetCoveringRows(
        IReadOnlyList<long> positions,
        IReadOnlyList<string> requiredColumns,
        out List<Dictionary<string, object>> rows);
}

/// <summary>
/// The covering payloads one engine index carries (issue #932). Not synchronized itself: the owning index's lock (or
/// the table's <c>rwLock</c>) guards the calls, exactly as it guards the positions the payloads sit beside.
/// </summary>
internal sealed class CoveringPayloadSet
{
    private CoveringPayload[] payloads = [];

    /// <summary>Gets whether this set holds no payload (the common case: no <c>INCLUDE</c> index on the column).</summary>
    internal bool IsEmpty => this.payloads.Length == 0;

    /// <summary>Adds the payload of one declared covering index.</summary>
    /// <param name="payload">The payload.</param>
    internal void Add(CoveringPayload payload) => this.payloads = [.. this.payloads, payload];

    /// <summary>Captures — or refreshes — the payload of one row in every payload of the set.</summary>
    /// <param name="row">The row being indexed.</param>
    /// <param name="position">The row's storage position.</param>
    internal void AddRow(Dictionary<string, object> row, long position)
    {
        foreach (var payload in this.payloads)
        {
            payload.Add(row, position);
        }
    }

    /// <summary>Drops one position's entry in every payload of the set.</summary>
    /// <param name="position">The row's storage position.</param>
    internal void DropRow(long position)
    {
        foreach (var payload in this.payloads)
        {
            payload.Remove(position);
        }
    }

    /// <summary>Drops every entry in every payload of the set.</summary>
    internal void Clear()
    {
        foreach (var payload in this.payloads)
        {
            payload.Clear();
        }
    }

    /// <summary>Whether any payload of the set stores <paramref name="column"/>.</summary>
    /// <param name="column">The column an UPDATE sets.</param>
    /// <returns><see langword="true"/> when a payload carries the column.</returns>
    internal bool Carries(string column)
    {
        foreach (var payload in this.payloads)
        {
            if (payload.Carries(column))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds the rows of a covered read from the first payload that covers the projection and holds every position.
    /// </summary>
    /// <param name="positions">The positions the index returned, in index order.</param>
    /// <param name="requiredColumns">The columns the statement asks for.</param>
    /// <param name="rows">The answered rows when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when a payload answered the read.</returns>
    internal bool TryBuildRows(
        IReadOnlyList<long> positions,
        IReadOnlyList<string> requiredColumns,
        out List<Dictionary<string, object>> rows)
    {
        rows = [];
        foreach (var payload in this.payloads)
        {
            if (payload.TryBuildRows(positions, requiredColumns, out rows))
            {
                return true;
            }
        }

        return false;
    }
}
