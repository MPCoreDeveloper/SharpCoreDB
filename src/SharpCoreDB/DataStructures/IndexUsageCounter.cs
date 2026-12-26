// <copyright file="IndexUsageCounter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System.Threading;

/// <summary>
/// The in-memory usage counters of one catalogue index (issue #933): point lookups (<c>seeks</c>), B-tree range scans
/// (<c>scans</c>), the index positions those lookups produced (<c>rows_returned</c>) and the UTC time of the last
/// recorded use.
/// <para>
/// The hot path bumps one <see cref="long"/> per recorded lookup with <see cref="Interlocked"/> and stores the
/// timestamp with a volatile write — no allocation, no lock. The counters live on the table handle and are therefore
/// reset when the database is opened; nothing is persisted.
/// </para>
/// </summary>
internal sealed class IndexUsageCounter
{
    private long seeks;
    private long scans;
    private long rowsReturned;
    private long lastUsedUtcTicks;

    /// <summary>Records a point lookup served by the index.</summary>
    /// <param name="rows">The number of index positions the lookup produced.</param>
    internal void RecordSeek(long rows) => this.Record(ref this.seeks, rows);

    /// <summary>Records a range scan served by the index.</summary>
    /// <param name="rows">The number of index positions the scan produced.</param>
    internal void RecordScan(long rows) => this.Record(ref this.scans, rows);

    /// <summary>Takes a consistent-enough snapshot for the catalogue views.</summary>
    /// <returns>The counters read at one moment.</returns>
    internal IndexUsageSnapshot Snapshot()
    {
        var ticks = Volatile.Read(ref this.lastUsedUtcTicks);
        return new IndexUsageSnapshot(
            Interlocked.Read(ref this.seeks),
            Interlocked.Read(ref this.scans),
            Interlocked.Read(ref this.rowsReturned),
            ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc));
    }

    private void Record(ref long counter, long rows)
    {
        Interlocked.Increment(ref counter);
        if (rows != 0)
        {
            Interlocked.Add(ref this.rowsReturned, rows);
        }

        Volatile.Write(ref this.lastUsedUtcTicks, DateTime.UtcNow.Ticks);
    }
}

/// <summary>
/// One catalogue index's usage as the <c>information_schema.index_usage</c> view and <c>PRAGMA index_usage</c> report
/// it (issue #933).
/// </summary>
/// <param name="Seeks">Point lookups served by the index.</param>
/// <param name="Scans">Range scans served by the index.</param>
/// <param name="RowsReturned">Index positions the lookups and scans produced.</param>
/// <param name="LastUsedUtc">UTC time of the last recorded use, or <see langword="null"/> when never used.</param>
public readonly record struct IndexUsageSnapshot(long Seeks, long Scans, long RowsReturned, DateTime? LastUsedUtc)
{
    /// <summary>The snapshot of an index that has not been used since the handle was opened.</summary>
    public static IndexUsageSnapshot None => new(0, 0, 0, null);
}
