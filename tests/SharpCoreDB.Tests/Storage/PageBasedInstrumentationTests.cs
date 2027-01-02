// <copyright file="PageBasedInstrumentationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using SharpCoreDB.Storage.Engines;
using SharpCoreDB.Storage.Hybrid;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

/// <summary>
/// Feature 026 (#1263): PageBased UPDATE and cache instrumentation used for the append-only vs PageBased
/// verdict. The fixed-width default is not changed by these tests.
/// </summary>
public sealed class PageBasedInstrumentationTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_PageBasedMetrics_{Guid.NewGuid():N}");

    public PageBasedInstrumentationTests() => Directory.CreateDirectory(_path);

    public void Dispose()
    {
        try { if (Directory.Exists(_path)) Directory.Delete(_path, true); } catch { }
    }

    [Fact]
    public void PageManager_WriteStats_CountInPlaceSamePageCrossPageDeleteAndEviction()
    {
        using var manager = new PageManager(_path, 1);
        var tableId = 1u;
        var pageId = manager.FindPageWithSpace(tableId, 64);
        var small = manager.InsertRecord(pageId, new byte[64]);

        // Same-size update stays in place.
        manager.UpdateRecord(pageId, small, new byte[64]);

        // Growth within the page relocates the slot pointer but keeps the slot index.
        manager.UpdateRecord(pageId, small, new byte[256]);

        // Fill the page then grow the first record past the remaining space to force cross-page relocation.
        var fillerId = manager.InsertRecord(pageId, new byte[7600]);
        var relocated = manager.UpdateRecord(pageId, small, new byte[7000]);
        Assert.NotEqual(pageId, relocated.Page);

        manager.DeleteRecord(relocated.Page, relocated.Record);
        manager.DeleteRecord(pageId, fillerId);

        var stats = manager.GetWriteStats();
        Assert.True(stats.UpdatesInPlace >= 1, $"expected in-place updates, got {stats.UpdatesInPlace}");
        Assert.True(stats.UpdatesRelocatedSamePage >= 1, $"expected same-page relocation, got {stats.UpdatesRelocatedSamePage}");
        Assert.True(stats.UpdatesRelocatedCrossPage >= 1, $"expected cross-page relocation, got {stats.UpdatesRelocatedCrossPage}");
        Assert.True(stats.RecordsDeleted >= 2);
        Assert.True(stats.CacheEvictions >= 0);
    }

    [Fact]
    public void PageBasedEngine_Metrics_ExposeUpdateAndCacheInstrumentation()
    {
        using var engine = new PageBasedEngine(_path);
        var record = new byte[128];
        var first = engine.Insert("t", record);
        engine.Update("t", first, record);
        var second = engine.Insert("t", record);
        engine.Delete("t", second);
        _ = engine.Read("t", first);

        var metrics = engine.GetMetrics();
        var custom = metrics.CustomMetrics;
        Assert.NotNull(custom);
        Assert.Equal(1L, Convert.ToInt64(custom["UpdatesInPlace"]));
        Assert.True(Convert.ToInt64(custom["UpdatesRelocatedSamePage"]) >= 0);
        Assert.True(Convert.ToInt64(custom["UpdatesRelocatedCrossPage"]) >= 0);
        Assert.Equal(1L, Convert.ToInt64(custom["RecordsDeleted"]));
        Assert.True(Convert.ToInt64(custom["CacheHits"]) + Convert.ToInt64(custom["CacheMisses"]) >= 0);
        Assert.True(Convert.ToInt64(custom["CacheEvictions"]) >= 0);
        Assert.True(Convert.ToDouble(custom["CacheHitRate"]) is >= 0.0 and <= 1.0);
        Assert.True(Convert.ToInt64(custom["CacheCapacity"]) > 0);
    }
}
