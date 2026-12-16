// <copyright file="ConcurrentCacheGateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Collections.Concurrent;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Unit tests for <see cref="ConcurrentCacheGate"/> (audit #9 follow-up, 2026-12-16): the O(1) capacity gate
/// that replaced <c>cache.Count &gt;= capacity</c> on the parser's <see cref="ConcurrentDictionary{TKey, TValue}"/>
/// caches. The gate keeps the previous "clear on capacity" policy and the same observable get-or-add result.
/// </summary>
public sealed class ConcurrentCacheGateTests
{
    [Fact]
    public void GetOrAdd_CachesByKey_AndRunsTheFactoryOnlyOnAMiss()
    {
        var cache = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        int count = 0;
        int built = 0;

        string? Factory(string key)
        {
            built++;
            return key.ToUpperInvariant();
        }

        Assert.Equal("ABC", ConcurrentCacheGate.GetOrAdd(cache, ref count, 16, "abc", Factory));
        Assert.Equal(1, built);
        Assert.Equal(1, count);
        Assert.Equal("ABC", ConcurrentCacheGate.GetOrAdd(cache, ref count, 16, "abc", Factory));
        Assert.Equal(1, built);

        // A factory result of null is cached as such: the second lookup is a hit, not a re-run.
        Assert.Null(ConcurrentCacheGate.GetOrAdd(cache, ref count, 16, "nil", static _ => null));
        Assert.Null(ConcurrentCacheGate.GetOrAdd(cache, ref count, 16, "nil", Factory));
        Assert.Equal(2, count);
    }

    [Fact]
    public void GetOrAdd_ClearsTheCacheWhenTheApproximateCountReachesCapacity()
    {
        var cache = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        int count = 0;
        int built = 0;

        string? Factory(string key)
        {
            built++;
            return key;
        }

        const int capacity = 8;
        for (int i = 0; i < capacity + 1; i++)
        {
            Assert.Equal("k" + i, ConcurrentCacheGate.GetOrAdd(cache, ref count, capacity, "k" + i, Factory));
        }

        Assert.Equal(capacity + 1, built);
        Assert.True(count <= capacity, $"Entry counter should have been reset by the capacity gate, was {count}.");

        // The clear happened at the boundary, so the first key is rebuilt (and returns the same value).
        built = 0;
        Assert.Equal("k0", ConcurrentCacheGate.GetOrAdd(cache, ref count, capacity, "k0", Factory));
        Assert.Equal(1, built);
    }
}
