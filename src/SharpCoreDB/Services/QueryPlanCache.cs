// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
namespace SharpCoreDB.Services;

using SharpCoreDB.Optimization;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

/// <summary>
/// LRU cache for compiled query plans keyed by normalized SQL + parameter shape.
/// Tracks hit/miss stats. Falls back to dynamic parsing on miss.
/// </summary>
public sealed class QueryPlanCache
{
    private readonly ConcurrentDictionary<string, CacheEntry> map = new();
    private readonly LinkedList<string> lru = new();
    private readonly object lruLock = new();
    private readonly int capacity;
    private long hits;
    private long misses;

    /// <summary>
    /// Cache entry containing cached and compiled plan with metadata.
    /// </summary>
    public sealed class CacheEntry
    {
        /// <summary>Gets the cache key (normalized SQL + parameter shape).</summary>
        public string Key { get; init; } = string.Empty;
        /// <summary>Gets the cached query plan parts.</summary>
        public DataStructures.CachedQueryPlan CachedPlan { get; init; } = new("", []);
        /// <summary>Gets the compiled plan, if available.</summary>
        public DataStructures.CompiledQueryPlan? CompiledPlan { get; init; }
        /// <summary>Gets the optimized physical plan, if available.</summary>
        public Optimization.PhysicalPlan? OptimizedPlan { get; init; }
        /// <summary>Estimated cost of the optimized plan.</summary>
        public double OptimizedCost { get; init; }
        /// <summary>Gets the UTC timestamp when cached.</summary>
        public DateTime CachedAtUtc { get; init; }
        private long accessCount;
        /// <summary>Gets or sets the total access count.</summary>
        public long AccessCount
        {
            get => Interlocked.Read(ref accessCount);
            set => Interlocked.Exchange(ref accessCount, value);
        }
        internal void Touch() => Interlocked.Increment(ref accessCount);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="QueryPlanCache"/> class.
    /// </summary>
    /// <param name="capacity">Maximum entries before LRU evicts.</param>
    public QueryPlanCache(int capacity)
    {
        this.capacity = Math.Max(16, capacity);
    }

    /// <summary>
    /// Gets existing entry or creates via factory and inserts with LRU maintenance.
    /// </summary>
    /// <param name="key">Normalized key.</param>
    /// <param name="factory">Factory to build entry on miss.</param>
    /// <returns>The cache entry.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CacheEntry GetOrAdd(string key, Func<string, CacheEntry> factory) =>
        GetOrAdd(key, factory, static (k, f) => f(k));

    /// <summary>
    /// State-passing overload of <see cref="GetOrAdd(string, Func{string, CacheEntry})"/>: the factory receives a
    /// value-type state instead of capturing locals, so the hit path — the common one — allocates neither a
    /// closure nor a delegate (2026-12-17, READ allocation probe: the old capturing lambda cost 96 B per call).
    /// </summary>
    /// <typeparam name="TState">The factory state type.</typeparam>
    /// <param name="key">Normalized key.</param>
    /// <param name="state">The state handed to <paramref name="factory"/> on a miss.</param>
    /// <param name="factory">Factory to build entry on miss; should be a static lambda.</param>
    /// <returns>The cache entry.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CacheEntry GetOrAdd<TState>(string key, TState state, Func<string, TState, CacheEntry> factory)
    {
        if (map.TryGetValue(key, out var entry))
        {
            Interlocked.Increment(ref hits);
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordPlanCacheHit();
            entry.Touch();
            // PERF: no LRU reorder on the hit path — it took lruLock and did an O(n)
            // LinkedList scan on every query (scalability bottleneck for concurrent
            // readers). LRU now reflects insertion order, which is sufficient for the
            // plan-cache eviction policy.
            return entry;
        }

        Interlocked.Increment(ref misses);
        SharpCoreDB.Diagnostics.DatabaseEventSource.Log.RecordPlanCacheMiss();
        var created = factory(key, state);
        // Insert into dict
        map[key] = created;
        // LRU insert
        InsertLru(key);
        // Evict if needed
        if (map.Count > capacity)
        {
            EvictLeastRecent();
        }
        return created;
    }

    /// <summary>
    /// Tries to retrieve a cached plan without updating LRU or hit count.
    /// Used for validation/lookup only. Completely lock-free on hit path.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="entry">The cache entry if found, null otherwise.</param>
    /// <returns>True if found, false otherwise.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetCachedPlan(string key, out CacheEntry? entry)
    {
        // Lock-free: direct dictionary lookup without any locking
        return map.TryGetValue(key, out entry);
    }

    /// <summary>
    /// Returns cache statistics.
    /// </summary>
    public (long Hits, long Misses, double HitRate, int Count) GetStatistics()
    {
        var h = Interlocked.Read(ref hits);
        var m = Interlocked.Read(ref misses);
        var total = h + m;
        var rate = total > 0 ? (double)h / total : 0d;
        return (h, m, rate, map.Count);
    }

    /// <summary>
    /// Clears cache and resets stats.
    /// </summary>
    public void Clear()
    {
        lock (lruLock)
        {
            map.Clear();
            lru.Clear();
            Interlocked.Exchange(ref hits, 0);
            Interlocked.Exchange(ref misses, 0);
        }
    }

    private void InsertLru(string key)
    {
        lock (lruLock)
        {
            lru.AddFirst(key);
        }
    }

    private void EvictLeastRecent()
    {
        lock (lruLock)
        {
            var tail = lru.Last;
            if (tail is null) return;
            var key = tail.Value;
            lru.RemoveLast();
            map.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Builds a cache key from normalized SQL and parameter shape (names ordered + types).
    /// </summary>
    public static string BuildKey(string normalizedSql, Dictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            // No-parameter queries use the normalized SQL itself as the cache key,
            // avoiding a per-call string concatenation on the hot path.
            return normalizedSql;
        }

        // v2 fast path: a single parameter avoids the OrderBy + list allocation. The enumerator is read
        // once directly (the LINQ `First()` boxed it) and the span overload of string.Concat builds the key
        // in one string allocation instead of a chain of temporaries.
        if (parameters.Count == 1)
        {
            string parameterName = string.Empty;
            object? parameterValue = null;
            var enumerator = parameters.GetEnumerator();
            if (enumerator.MoveNext())
            {
                parameterName = enumerator.Current.Key;
                parameterValue = enumerator.Current.Value;
            }

            var typeName = parameterValue?.GetType().Name ?? "null";
            return string.Concat(normalizedSql, "|p:", parameterName, ":", typeName);
        }

        var parts = new List<string>(parameters.Count);
        foreach (var kv in parameters.OrderBy(k => k.Key))
        {
            var typeName = kv.Value?.GetType().Name ?? "null";
            parts.Add(kv.Key + ":" + typeName);
        }
        return string.Concat(normalizedSql, "|p:", string.Join(',', parts));
    }

    /// <summary>
    /// Normalizes SQL by trimming and collapsing whitespace.
    /// Lightweight to maximize hit rate without changing semantics.
    /// v2: manual whitespace collapse — the previous Regex.Replace allocated a Regex
    /// instance and intermediate strings on every query (hot path).
    /// </summary>
    public static string NormalizeSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return string.Empty;

        // v2 fast path: if the string is already trimmed and contains no whitespace runs,
        // return it unchanged (avoids an allocation on every cached-query call).
        bool needsNormalization = false;
        bool previousWasSpace = false;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\'')
            {
                // A literal is data: its whitespace is never collapsed, so it never asks for normalisation either.
                int end = SqlLiteralScanner.SkipLiteral(sql, i);
                if (end < 0)
                {
                    break;
                }

                i = end;
                previousWasSpace = false;
                continue;
            }

            if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f' || c == '\v')
            {
                if (previousWasSpace || i == 0 || i == sql.Length - 1)
                {
                    needsNormalization = true;
                    break;
                }

                previousWasSpace = true;
            }
            else
            {
                previousWasSpace = false;
            }

            i++;
        }

        return needsNormalization ? CollapseWhitespace(sql.Trim()) : sql;
    }

    /// <summary>
    /// Collapses runs of whitespace into a single space with zero regex/LINQ allocations. A single-quoted literal is
    /// copied unchanged: the normalised text is the plan cache's key, so collapsing inside a literal made
    /// <c>'a  b'</c> and <c>'a b'</c> one statement, and the second query was answered with the first one's plan.
    /// </summary>
    private static string CollapseWhitespace(string value)
    {
        if (value.Length == 0)
            return value;

        var buffer = new char[value.Length];
        int write = 0;
        bool previousWasSpace = false;

        int i = 0;
        while (i < value.Length)
        {
            char c = value[i];
            if (c == '\'')
            {
                int end = SqlLiteralScanner.SkipLiteral(value, i);
                end = end < 0 ? value.Length : end;
                value.CopyTo(i, buffer, write, end - i);
                write += end - i;
                i = end;
                previousWasSpace = false;
                continue;
            }

            if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f' || c == '\v')
            {
                if (!previousWasSpace)
                {
                    buffer[write++] = ' ';
                    previousWasSpace = true;
                }
            }
            else
            {
                buffer[write++] = c;
                previousWasSpace = false;
            }

            i++;
        }

        return new string(buffer, 0, write);
    }
}
