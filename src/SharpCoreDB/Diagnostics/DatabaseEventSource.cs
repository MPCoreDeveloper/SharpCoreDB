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
    }

    public void IncrementSelect() => _selectCounter.Increment();

    public void IncrementInsert() => _insertCounter.Increment();

    public void IncrementUpdate() => _updateCounter.Increment();

    public void IncrementDelete() => _deleteCounter.Increment();
}
