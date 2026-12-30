// <copyright file="EventCountersTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Threading;
using Xunit;

/// <summary>
/// Spec 019 T026 (#1139): opt-in EventCounters listener test. The provider "SharpCoreDB" is inert until an
/// EventListener enables it; when enabled, cache/plan/index counters are emitted to the listener.
/// </summary>
public sealed class EventCountersTests : IDisposable
{
    private readonly string _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_EventCounters_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Fact]
    public void EventListener_SeesCachePlanAndIndexUsageCounters()
    {
        using var listener = new CounterListener();
        listener.Enable(SharpCoreDB.Diagnostics.DatabaseEventSource.Log);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        using var db = (Database)factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            StorageEngineType = StorageEngineType.AppendOnly,
            EnableHashIndexes = true,
            EnablePageCache = true,
        });
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        var rows = new List<Dictionary<string, object>>();
        for (int i = 0; i < 80; i++)
        {
            rows.Add(new Dictionary<string, object> { ["id"] = i + 1, ["name"] = $"User{i:D3}", ["age"] = 20 + i });
        }
        db.InsertBatch("docs", rows);
        db.Flush();

        var parameters = new Dictionary<string, object?> { ["@id"] = 1 };
        for (int i = 0; i < 10; i++)
        {
            parameters["@id"] = (i % 20) + 1;
            _ = db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", parameters);
        }

        db.ExecuteSQL("UPDATE docs SET age = age + 1 WHERE id = 1");
        _ = db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", parameters);

        // EventCounter payloads are emitted on the configured interval by the runtime timer.
        string[] expected = ["record-cache-hits", "record-cache-misses", "plan-cache-hits",
            "plan-cache-misses", "index-usage-cache-hits", "index-usage-cache-misses"];
        Assert.True(
            SpinWait.SpinUntil(() => listener.Snapshot().IsSupersetOf(expected), TimeSpan.FromSeconds(10)),
            "Expected EventCounter payloads were not emitted in time.");
        var snapshot = listener.Snapshot();
        Assert.Contains("record-cache-hits", snapshot);
        Assert.Contains("record-cache-misses", snapshot);
        Assert.Contains("plan-cache-hits", snapshot);
        Assert.Contains("plan-cache-misses", snapshot);
        Assert.Contains("index-usage-cache-hits", snapshot);
        Assert.Contains("index-usage-cache-misses", snapshot);
    }

    private sealed class CounterListener : EventListener
    {
        private readonly HashSet<string> names = new(StringComparer.Ordinal);

        public void Enable(EventSource eventSource)
        {
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "0.2" });
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != "EventCounters" || eventData.Payload is not { Count: > 0 })
            {
                return;
            }

            // In-process EventListener delivers System.Diagnostics.Tracing.EventPayload (generic dictionary);
            // out-of-process tools receive the serialized non-generic IDictionary. Support both shapes.
            object? payload = eventData.Payload[0];
            string? name = payload switch
            {
                IDictionary<string, object?> generic when generic.TryGetValue("Name", out var value) => value as string,
                IDictionary<string, object> legacy when legacy.TryGetValue("Name", out var value) => value as string,
                IDictionary nonGeneric when nonGeneric["Name"] is string value => value,
                _ => null,
            };
            if (name is not null)
            {
                lock (names)
                {
                    names.Add(name);
                }
            }
        }

        public HashSet<string> Snapshot()
        {
            lock (names)
            {
                return [.. names];
            }
        }
    }
}
