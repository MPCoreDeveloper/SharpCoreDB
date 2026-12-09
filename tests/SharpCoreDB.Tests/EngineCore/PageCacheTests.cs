// <copyright file="PageCacheTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using System.Buffers;
using SharpCoreDB.Core.Cache;
using Xunit;

/// <summary>
/// Pins the page frame and the page cache contract (issue #630, the <c>Core/Cache/**</c> part of the
/// <c>engine-core</c> mutation slice): the dirty/pin/latch state machine that decides whether a page may be evicted,
/// and the cache's hit/miss accounting and flush callback.
/// </summary>
public sealed class PageCacheTests
{
    private const int PageSize = 64;

    [Fact]
    public void PageFrame_ExposesABufferOfTheConfiguredSize()
    {
        using var frame = new PageFrame(pageId: 3, pageSize: PageSize, MemoryPool<byte>.Shared);

        Assert.Equal(3, frame.PageId);
        Assert.Equal(PageSize, frame.Buffer.Length);
        Assert.False(frame.IsDirty);
        Assert.Equal(0, frame.PinCount);
    }

    [Fact]
    public void PageFrame_DirtyFlag_Toggles()
    {
        using var frame = new PageFrame(1, PageSize, MemoryPool<byte>.Shared);

        frame.MarkDirty();
        Assert.True(frame.IsDirty);

        frame.ClearDirty();
        Assert.False(frame.IsDirty);
    }

    [Fact]
    public void PageFrame_PinAndUnpin_TrackTheCount()
    {
        using var frame = new PageFrame(1, PageSize, MemoryPool<byte>.Shared);

        Assert.Equal(1, frame.Pin());
        Assert.Equal(2, frame.Pin());
        Assert.Equal(1, frame.Unpin());
        Assert.Equal(0, frame.Unpin());
    }

    [Fact]
    public void PageFrame_CanEvict_FollowsThePinsAndTheLatch()
    {
        using var frame = new PageFrame(1, PageSize, MemoryPool<byte>.Shared);

        Assert.True(frame.CanEvict());

        frame.Pin();
        Assert.False(frame.CanEvict());
        frame.Unpin();

        Assert.True(frame.TryLatch());
        Assert.True(frame.IsLatched);
        Assert.False(frame.CanEvict());

        frame.Unlatch();
        Assert.False(frame.IsLatched);
        Assert.True(frame.CanEvict());
    }

    [Fact]
    public void PageFrame_DirtyFlag_DoesNotBlockEviction_BecauseTheCacheFlushesInstead()
    {
        using var frame = new PageFrame(1, PageSize, MemoryPool<byte>.Shared);

        frame.MarkDirty();

        // CanEvict is the pin/latch guard only — a dirty page is written out through the cache's flush callback.
        Assert.True(frame.IsDirty);
        Assert.True(frame.CanEvict());
    }

    [Fact]
    public void PageFrame_TryLatch_IsExclusive()
    {
        using var frame = new PageFrame(1, PageSize, MemoryPool<byte>.Shared);

        Assert.True(frame.TryLatch());
        Assert.False(frame.TryLatch());

        frame.Unlatch();
        Assert.True(frame.TryLatch());
    }

    [Fact]
    public void PageCache_GetPage_Twice_ReturnsTheSameFrameAndCountsOneMissOneHit()
    {
        using var cache = new PageCache(capacity: 2, pageSize: PageSize);

        var first = cache.GetPage(1, _ => new byte[PageSize]);
        var second = cache.GetPage(1, _ => new byte[PageSize]);

        Assert.Same(first, second);
        Assert.Equal(1, cache.Statistics.Misses);
        Assert.Equal(1, cache.Statistics.Hits);
    }

    [Fact]
    public void PageCache_MarkDirtyThenFlush_InvokesTheCallbackWithThePageData()
    {
        using var cache = new PageCache(capacity: 2, pageSize: PageSize);
        var frame = cache.GetPage(1, _ => new byte[PageSize]);
        frame.Buffer[0] = 0x5A;

        cache.MarkDirty(1);
        int flushedPage = -1;
        byte firstByte = 0;
        cache.FlushPage(1, (pageId, data) =>
        {
            flushedPage = pageId;
            firstByte = data[0];
        });

        Assert.Equal(1, flushedPage);
        Assert.Equal(0x5A, firstByte);
        Assert.False(frame.IsDirty);
    }

    [Fact]
    public void PageCache_UnpinOfAnUnknownPage_Throws()
    {
        using var cache = new PageCache(capacity: 2, pageSize: PageSize);

        Assert.Throws<InvalidOperationException>(() => cache.UnpinPage(99));
    }

    [Fact]
    public void PageCache_PinPage_OfAnAbsentPage_ReturnsFalse()
    {
        using var cache = new PageCache(capacity: 2, pageSize: PageSize);

        Assert.False(cache.PinPage(99));
    }

    [Fact]
    public void PageCache_Clear_DropsTheCachedFrame()
    {
        using var cache = new PageCache(capacity: 2, pageSize: PageSize);
        var first = cache.GetPage(1, _ => new byte[PageSize]);
        cache.UnpinPage(1);

        cache.Clear();

        var reloaded = cache.GetPage(1, _ => new byte[PageSize]);

        Assert.NotSame(first, reloaded);
    }
}
