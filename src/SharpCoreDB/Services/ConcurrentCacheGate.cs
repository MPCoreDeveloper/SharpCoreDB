// <copyright file="ConcurrentCacheGate.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Concurrent;
using System.Threading;

/// <summary>
/// The capacity gate for the parser's static <see cref="ConcurrentDictionary{TKey, TValue}"/> caches
/// (audit #9 follow-up, 2026-12-16).
/// </summary>
/// <remarks>
/// <para>
/// Why it exists: <see cref="ConcurrentDictionary{TKey, TValue}.Count"/> is not O(1) — it takes every
/// bucket lock and counts the entries. The parser's caches used <c>cache.Count &gt;= capacity</c> as the
/// eviction gate on every miss, so the gate alone cost O(entries) per miss once the cache was warm:
/// the probe measured <c>SqlFunctionNames.FindUnknownCall</c> at 28–30 µs per unique expression and
/// <c>SqlScalarExpression.TryParse</c> at 24–38 µs per unique expression (a ~50-character scan or parse is
/// a few hundred nanoseconds), while the same <c>Count</c> guard on a 4,000-entry dictionary measured 40 µs.
/// </para>
/// <para>
/// The gate reads an <see cref="Interlocked"/>-maintained approximate entry count instead
/// (<see cref="Volatile.Read(ref int)"/>, <see cref="Interlocked.Exchange(ref int, int)"/> on clear,
/// <see cref="Interlocked.Increment(ref int)"/> on a successful add). This is the same pattern
/// <c>QueryCache.GetOrAdd</c> adopted on 2026-09-16 for the same reason (25.3 µs per statement there);
/// the dictionary's real count is never read on the hot path. The counter is only a gate: a concurrent
/// clear can leave it momentarily out of step with the dictionary — acceptable for a cache whose bound
/// is not a correctness property.
/// </para>
/// </remarks>
internal static class ConcurrentCacheGate
{
    /// <summary>
    /// Returns the cached value for <paramref name="key"/>, or runs <paramref name="factory"/> on a miss and
    /// caches the result. Clears the cache when the approximate entry count has reached
    /// <paramref name="capacity"/> before inserting (the pre-existing "a full clear keeps the bound
    /// trivially" policy, now with an O(1) gate).
    /// </summary>
    /// <typeparam name="TValue">The cached value type.</typeparam>
    /// <param name="cache">The cache dictionary.</param>
    /// <param name="entryCount">The cache's approximate entry counter (one static field per cache).</param>
    /// <param name="capacity">The cache's capacity.</param>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">Builds the value on a miss; must be deterministic for a given key.</param>
    /// <returns>The cached or newly built value.</returns>
    internal static TValue? GetOrAdd<TValue>(
        ConcurrentDictionary<string, TValue?> cache,
        ref int entryCount,
        int capacity,
        string key,
        Func<string, TValue?> factory)
        where TValue : class
    {
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (Volatile.Read(ref entryCount) >= capacity)
        {
            cache.Clear();
            Interlocked.Exchange(ref entryCount, 0);
        }

        var value = factory(key);
        if (cache.TryAdd(key, value))
        {
            Interlocked.Increment(ref entryCount);
        }

        return value;
    }
}
