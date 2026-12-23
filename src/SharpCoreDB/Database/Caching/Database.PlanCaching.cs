// <copyright file="Database.PlanCaching.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using SharpCoreDB.Services;
using SharpCoreDB.DataStructures;
using System.Runtime.CompilerServices;

/// <summary>
/// Database implementation - Query Plan Caching partial class.
/// Provides automatic, transparent query plan caching for SELECT, INSERT, UPDATE, DELETE.
/// 
/// Location: Database/Caching/Database.PlanCaching.cs
/// Purpose: Manage query plan cache lifecycle, normalize SQL, cache lookups
/// Performance: Lock-free reads on cache hit path, minimal overhead (10-20 cycles)
/// Thread-safety: Uses ConcurrentDictionary for thread-safe cache operations
/// </summary>
public partial class Database
{
    /// <summary>
    /// Gets the query plan cache, initializing if needed.
    /// Lazy initialization to avoid allocation for databases with caching disabled.
    /// </summary>
    private QueryPlanCache GetPlanCache()
    {
        // Lock-free fast path: if already initialized, return immediately (typical case)
        var cache = planCache;
        if (cache is not null)
            return cache;

        // Slow path: initialize on first access
        lock (_walLock)
        {
            cache = planCache;
            if (cache is null)
            {
                cache = planCache = new QueryPlanCache(config?.CompiledPlanCacheCapacity ?? BufferConstants.DEFAULT_QUERY_CACHE_SIZE);
            }
        }

        return cache;
    }

    /// <summary>
    /// Determines if query plan caching is enabled.
    /// Returns false if already disabled via config.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsPlanCachingEnabled() => config?.EnableCompiledPlanCache ?? true;

    // B8: memoizes the normalized SQL per exact SQL text. The same statement text is
    // normalized on every ExecuteQuery call otherwise (trim + whitespace collapse + string
    // allocation) — for repeated point-lookups this cache turns 10K normalizations into 10K
    // dictionary lookups.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _normalizedSqlCache =
        new(System.StringComparer.Ordinal);

    // 2026-12-23: _normalizedSqlCache is keyed by the *exact* SQL text (literals included), so an
    // application that inlines values produces one entry per distinct statement with nothing ever
    // evicting it. The sibling _planCacheKeys memo is capped; this one had no bound, so it grew
    // without limit. Bound it the same way (a volatile counter that only ever over-clears).
    private const int NormalizedSqlCacheCapacity = 4096;
    private int _normalizedSqlCacheCount;

    // 2026-12-17: the cache-key *string* itself was rebuilt on every parameterized call — the
    // probe measured QueryPlanCache.BuildKey at 248 B/call plus the BuildCacheKey suffix concat at
    // ~146 B/call (~390 B of a 1.7 KB read). The key is a pure function of (normalized SQL, command
    // type, parameter name, parameter type), so a zero-allocation shape key memoizes it for the
    // no-parameter and single-parameter forms (the multi-parameter form keeps the old builder).
    private const int PlanCacheKeyCapacity = 1024;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PlanCacheKey, string> _planCacheKeys = new();
    private int _planCacheKeyCount;

    /// <summary>
    /// Shape of a plan-cache key, without the materialised key string: the normalized SQL, the
    /// command type and — for a single parameter — its name and value type. Value equality keeps the
    /// memoisation correct even if a caller passes a fresh normalized string (normalization disabled).
    /// </summary>
    private readonly struct PlanCacheKey(string sql, SqlCommandType commandType, string? parameterName, Type? parameterType)
        : IEquatable<PlanCacheKey>
    {
        public string Sql { get; } = sql;

        public SqlCommandType CommandType { get; } = commandType;

        public string? ParameterName { get; } = parameterName;

        public Type? ParameterType { get; } = parameterType;

        public bool Equals(PlanCacheKey other) =>
            CommandType == other.CommandType
            && ParameterType == other.ParameterType
            && (ReferenceEquals(Sql, other.Sql) || string.Equals(Sql, other.Sql, StringComparison.Ordinal))
            && (ReferenceEquals(ParameterName, other.ParameterName)
                || string.Equals(ParameterName, other.ParameterName, StringComparison.Ordinal));

        public override bool Equals(object? obj) => obj is PlanCacheKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Sql, (int)CommandType, ParameterName, ParameterType);
    }

    /// <summary>
    /// B8: returns the normalized SQL, memoized per exact input text.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string GetNormalizedSql(string sql)
    {
        if (!(config?.NormalizeSqlForPlanCache ?? true))
        {
            return sql;
        }

        if (_normalizedSqlCache.TryGetValue(sql, out var normalized))
        {
            return normalized;
        }

        normalized = QueryPlanCache.NormalizeSql(sql.Trim());

        if (Volatile.Read(ref _normalizedSqlCacheCount) >= NormalizedSqlCacheCapacity)
        {
            _normalizedSqlCache.Clear();
            Interlocked.Exchange(ref _normalizedSqlCacheCount, 0);
        }

        if (_normalizedSqlCache.TryAdd(sql, normalized))
        {
            Interlocked.Increment(ref _normalizedSqlCacheCount);
        }

        return normalized;
    }

    /// <summary>
    /// Returns the plan-cache key for <paramref name="normalizedSql"/>, memoized by
    /// <see cref="PlanCacheKey"/> for the no-parameter and single-parameter forms so a repeated
    /// prepared-style query does not rebuild the key string on every call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string GetCacheKey(string normalizedSql, Dictionary<string, object?>? parameters, SqlCommandType commandType)
    {
        if (parameters is { Count: > 1 })
        {
            return BuildCacheKey(normalizedSql, parameters, commandType);
        }

        string? parameterName = null;
        Type? parameterType = null;
        if (parameters is { Count: 1 })
        {
            var pair = parameters.GetEnumerator();
            if (pair.MoveNext())
            {
                parameterName = pair.Current.Key;
                parameterType = pair.Current.Value?.GetType();
            }
        }

        var shape = new PlanCacheKey(normalizedSql, commandType, parameterName, parameterType);
        if (_planCacheKeys.TryGetValue(shape, out var cached))
        {
            return cached;
        }

        var key = BuildCacheKey(normalizedSql, parameters, commandType);
        if (Volatile.Read(ref _planCacheKeyCount) >= PlanCacheKeyCapacity)
        {
            _planCacheKeys.Clear();
            Interlocked.Exchange(ref _planCacheKeyCount, 0);
        }

        if (_planCacheKeys.TryAdd(shape, key))
        {
            Interlocked.Increment(ref _planCacheKeyCount);
        }

        return key;
    }

    /// <summary>
    /// Caches a query plan for DML operations (INSERT, UPDATE, DELETE).
    /// Normalizes SQL and parameters to maximize cache hit rate.
    /// </summary>
    /// <param name="sql">The SQL statement to cache.</param>
    /// <param name="parameters">Optional parameters bound to the query.</param>
    /// <param name="commandType">Type of command (SELECT, INSERT, UPDATE, DELETE).</param>
    /// <returns>Cached query plan entry, or null if caching disabled.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal QueryPlanCache.CacheEntry? GetOrAddPlan(string sql, Dictionary<string, object?>? parameters, SqlCommandType commandType)
    {
        if (!IsPlanCachingEnabled())
            return null;

        var normalized = GetNormalizedSql(sql);
        
        var key = GetCacheKey(normalized, parameters, commandType);
        var cache = GetPlanCache();

        return cache.GetOrAdd(key, (sql, normalized), static (entryKey, state) =>
        {
            var parts = SqlLiteralScanner.SplitStatement(state.normalized);
            var cachedPlan = new CachedQueryPlan(state.sql, parts);

            return new QueryPlanCache.CacheEntry
            {
                Key = entryKey,
                CachedPlan = cachedPlan,
                CompiledPlan = null,
                CachedAtUtc = DateTime.UtcNow
            };
        });
    }

    /// <summary>
    /// Retrieves a cached plan without modifying cache state.
    /// Used for validation/lookup only, does not update LRU.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CachedQueryPlan? TryGetCachedPlan(string sql, Dictionary<string, object?>? parameters, SqlCommandType commandType)
    {
        if (!IsPlanCachingEnabled() || planCache is null)
            return null;

        var normalized = GetNormalizedSql(sql);
        
        var key = GetCacheKey(normalized, parameters, commandType);

        // Fast path: direct dictionary lookup without lock
        if (planCache.TryGetCachedPlan(key, out var entry))
            return entry?.CachedPlan;

        return null;
    }

    /// <summary>
    /// Normalizes SQL for plan caching by:
    /// - Trimming whitespace
    /// - Collapsing multiple spaces
    /// - Preserving original semantics
    /// 
    /// Avoids: uppercasing (preserves case), string allocations where possible.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string NormalizeSqlForCaching(ReadOnlySpan<char> sql)
    {
        if (sql.IsEmpty)
            return string.Empty;

        var trimmed = sql.Trim();
        if (trimmed.IsEmpty)
            return string.Empty;

        // Use QueryPlanCache's normalization (proven, tested)
        return QueryPlanCache.NormalizeSql(trimmed.ToString());
    }

    /// <summary>
    /// Builds a cache key combining:
    /// - Normalized SQL
    /// - Parameter names and types (if any)
    /// - Command type
    /// 
    /// Ensures different DML operations don't share cache entries.
    /// Example key: "INSERT INTO users VALUES|p:@name:String|INSERT"
    /// </summary>
    /// <summary>
    /// Per-command-type cache-key suffixes, built once. <see cref="BuildCacheKey"/> runs on every
    /// DML ExecuteSQL, and deriving the suffix per call allocated two strings (ToString +
    /// ToUpperInvariant) on top of the concatenation.
    /// </summary>
    private static readonly string[] CacheKeySuffixByCommandType = BuildCacheKeySuffixes();

    private static string[] BuildCacheKeySuffixes()
    {
        var values = Enum.GetValues<SqlCommandType>();
        int max = 0;
        foreach (var value in values)
        {
            max = Math.Max(max, (int)value);
        }

        var map = new string[max + 1];
        foreach (var value in values)
        {
            map[(int)value] = "|" + value.ToString().ToUpperInvariant();
        }

        return map;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string BuildCacheKey(string normalizedSql, Dictionary<string, object?>? parameters, SqlCommandType commandType)
    {
        var baseKey = QueryPlanCache.BuildKey(normalizedSql, parameters);
        return string.Concat(baseKey, CacheKeySuffixByCommandType[(int)commandType]);
    }

    /// <summary>
    /// Clears the query plan cache.
    /// Called during Dispose or explicit cache reset.
    /// </summary>
    internal void ClearPlanCache()
    {
        planCache?.Clear();
        planCache = null;
    }

    /// <summary>
    /// Gets plan cache statistics for diagnostics.
    /// Returns zeros if cache not initialized or disabled.
    /// </summary>
    internal (long Hits, long Misses, double HitRate, int Count) GetPlanCacheStats()
    {
        return planCache?.GetStatistics() ?? (0, 0, 0, 0);
    }
}

/// <summary>
/// SQL command type enumeration for cache key differentiation.
/// Ensures INSERT, UPDATE, DELETE don't share cache entries despite similar query patterns.
/// </summary>
internal enum SqlCommandType
{
    /// <summary>SELECT statement</summary>
    SELECT = 0,

    /// <summary>INSERT statement</summary>
    INSERT = 1,

    /// <summary>UPDATE statement</summary>
    UPDATE = 2,

    /// <summary>DELETE statement</summary>
    DELETE = 3,

    /// <summary>Other statements (DDL, TCL, etc.)</summary>
    OTHER = 4
}
