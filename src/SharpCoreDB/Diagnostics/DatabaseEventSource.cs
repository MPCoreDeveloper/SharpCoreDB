// <copyright file="DatabaseEventSource.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Diagnostics;

using System.Diagnostics.Tracing;

/// <summary>
/// Process-wide event counters for the engine's statement mix, exposed to
/// <c>dotnet-counters monitor --process-id &lt;pid&gt;</c> under the provider name <c>SharpCoreDB</c>
/// (issue #885). Additive only: it never changes engine behaviour, and every counter is inert until a
/// listener (dotnet-counters) enables the provider, so the statement path pays one <c>IsEnabled()</c>
/// check when nobody is listening.
/// </summary>
[EventSource(Name = "SharpCoreDB")]
internal sealed class DatabaseEventSource : EventSource
{
    /// <summary>Gets the singleton instance; the counters live for the process lifetime.</summary>
    public static readonly DatabaseEventSource Log = new();

    private readonly IncrementingEventCounter _selectCounter;
    private readonly IncrementingEventCounter _insertCounter;
    private readonly IncrementingEventCounter _updateCounter;
    private readonly IncrementingEventCounter _deleteCounter;
    private readonly IncrementingEventCounter _recordCacheHits;
    private readonly IncrementingEventCounter _recordCacheMisses;
    private readonly IncrementingEventCounter _recordCacheEvictions;
    private readonly IncrementingEventCounter _planCacheHits;
    private readonly IncrementingEventCounter _planCacheMisses;
    private readonly IncrementingEventCounter _indexUsageCacheHits;
    private readonly IncrementingEventCounter _indexUsageCacheMisses;
    private readonly IncrementingEventCounter _lockWaits;

    private DatabaseEventSource()
    {
        _selectCounter = new IncrementingEventCounter("select-count", this)
        {
            DisplayName = "SELECT statements",
            DisplayUnits = "ops",
        };

        _insertCounter = new IncrementingEventCounter("insert-count", this)
        {
            DisplayName = "INSERT statements",
            DisplayUnits = "ops",
        };

        _updateCounter = new IncrementingEventCounter("update-count", this)
        {
            DisplayName = "UPDATE statements",
            DisplayUnits = "ops",
        };

        _deleteCounter = new IncrementingEventCounter("delete-count", this)
        {
            DisplayName = "DELETE statements",
            DisplayUnits = "ops",
        };

        // Spec 019 T026 (#1139): opt-in tail/cache counters (inert until a listener enables the provider).
        _recordCacheHits = new IncrementingEventCounter("record-cache-hits", this)
        {
            DisplayName = "Record read cache hits",
            DisplayUnits = "hits",
        };
        _recordCacheMisses = new IncrementingEventCounter("record-cache-misses", this)
        {
            DisplayName = "Record read cache misses",
            DisplayUnits = "misses",
        };
        _recordCacheEvictions = new IncrementingEventCounter("record-cache-evictions", this)
        {
            DisplayName = "Record read cache evictions",
            DisplayUnits = "pages",
        };
        _planCacheHits = new IncrementingEventCounter("plan-cache-hits", this)
        {
            DisplayName = "Query plan cache hits",
            DisplayUnits = "hits",
        };
        _planCacheMisses = new IncrementingEventCounter("plan-cache-misses", this)
        {
            DisplayName = "Query plan cache misses",
            DisplayUnits = "misses",
        };
        _indexUsageCacheHits = new IncrementingEventCounter("index-usage-cache-hits", this)
        {
            DisplayName = "Index usage catalogue-map cache hits",
            DisplayUnits = "hits",
        };
        _indexUsageCacheMisses = new IncrementingEventCounter("index-usage-cache-misses", this)
        {
            DisplayName = "Index usage catalogue-map cache misses",
            DisplayUnits = "misses",
        };
        _lockWaits = new IncrementingEventCounter("statement-lock-waits", this)
        {
            DisplayName = "Statement lock waits",
            DisplayUnits = "waits",
        };
    }

    public void IncrementSelect() => _selectCounter.Increment();

    public void IncrementInsert() => _insertCounter.Increment();

    public void IncrementUpdate() => _updateCounter.Increment();

    public void IncrementDelete() => _deleteCounter.Increment();

    // IncrementingEventCounter.Increment is allocation-free and only emits when the source is enabled by a
    // listener; with no listener these calls are a plain counter increment (same pattern as the statement counters).
    public void RecordRecordCacheHit() => _recordCacheHits.Increment();
    public void RecordRecordCacheMiss() => _recordCacheMisses.Increment();
    public void RecordRecordCacheEviction(long count = 1) => _recordCacheEvictions.Increment(count);
    public void RecordPlanCacheHit() => _planCacheHits.Increment();
    public void RecordPlanCacheMiss() => _planCacheMisses.Increment();
    public void RecordIndexUsageCacheHit() => _indexUsageCacheHits.Increment();
    public void RecordIndexUsageCacheMiss() => _indexUsageCacheMisses.Increment();
    public void RecordStatementLockWait() => _lockWaits.Increment();
}
