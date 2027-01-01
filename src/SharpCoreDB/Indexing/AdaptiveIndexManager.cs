// <copyright file="AdaptiveIndexManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Indexing;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Adaptive index manager - self-tuning indexes based on query patterns.
/// C# 15: Primary constructors, modern patterns, auto-tuning.
/// 
/// ✅ SCDB Phase 9: Index Enhancements
/// 
/// Purpose:
/// - Analyze query patterns
/// - Automatically create missing indexes
/// - Track index usage statistics
/// - Recommend index improvements
/// - Remove unused indexes
/// </summary>
public sealed class AdaptiveIndexManager : IDisposable
{
    private readonly Dictionary<string, QueryPattern> _queryPatterns = [];
    private readonly Dictionary<string, IndexUsageStats> _indexUsage = [];
    private readonly Dictionary<string, IndexHealthSnapshot> _indexHealth = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _createdIndexes = [];
    private readonly Lock _lock = new();
    private readonly AdaptiveIndexOptions _options;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdaptiveIndexManager"/> class.
    /// </summary>
    public AdaptiveIndexManager(AdaptiveIndexOptions? options = null)
    {
        _options = options ?? AdaptiveIndexOptions.Default;
    }

    /// <summary>Gets the number of tracked query patterns.</summary>
    public int QueryPatternCount
    {
        get
        {
            lock (_lock)
            {
                return _queryPatterns.Count;
            }
        }
    }

    /// <summary>Gets the number of auto-created indexes.</summary>
    public int AutoCreatedIndexCount
    {
        get
        {
            lock (_lock)
            {
                return _createdIndexes.Count;
            }
        }
    }

    /// <summary>
    /// Records a query execution.
    /// </summary>
    public void RecordQuery(string tableName, IEnumerable<string> columns, string? whereClause = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);

        var columnList = columns.ToList();
        if (columnList.Count == 0)
            return;

        var patternKey = GeneratePatternKey(tableName, columnList, whereClause);

        lock (_lock)
        {
            if (!_queryPatterns.TryGetValue(patternKey, out var pattern))
            {
                pattern = new QueryPattern
                {
                    TableName = tableName,
                    Columns = columnList,
                    WhereClause = whereClause,
                    ExecutionCount = 0,
                    LastExecuted = DateTime.UtcNow
                };
                _queryPatterns[patternKey] = pattern;
            }

            pattern.ExecutionCount++;
            pattern.LastExecuted = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Records index usage.
    /// </summary>
    public void RecordIndexUsage(string indexName, long rowsScanned, TimeSpan executionTime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        lock (_lock)
        {
            if (!_indexUsage.TryGetValue(indexName, out var stats))
            {
                stats = new IndexUsageStats
                {
                    IndexName = indexName,
                    UsageCount = 0,
                    TotalRowsScanned = 0,
                    TotalExecutionTime = TimeSpan.Zero,
                    LastUsed = DateTime.UtcNow
                };
                _indexUsage[indexName] = stats;
            }

            stats.UsageCount++;
            stats.TotalRowsScanned += rowsScanned;
            stats.TotalExecutionTime += executionTime;
            stats.LastUsed = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Analyzes query patterns and recommends indexes.
    /// </summary>
    public IEnumerable<IndexRecommendation> GetRecommendations()
    {
        lock (_lock)
        {
            var recommendations = new List<IndexRecommendation>();

            foreach (var pattern in _queryPatterns.Values)
            {
                // Recommend if query is executed frequently
                if (pattern.ExecutionCount >= _options.MinExecutionCountForRecommendation)
                {
                    var indexName = GenerateIndexName(pattern.TableName, pattern.Columns);

                    // Check if index already exists or was created
                    if (!_createdIndexes.Contains(indexName))
                    {
                        var recommendation = new IndexRecommendation
                        {
                            IndexName = indexName,
                            TableName = pattern.TableName,
                            Columns = pattern.Columns,
                            WhereClause = pattern.WhereClause,
                            Reason = $"Frequently executed query ({pattern.ExecutionCount} times)",
                            Priority = CalculatePriority(pattern),
                            EstimatedImpact = EstimateImpact(pattern)
                        };

                        recommendations.Add(recommendation);
                    }
                }
            }

            return recommendations.OrderByDescending(r => r.Priority);
        }
    }

    /// <summary>
    /// Gets unused indexes that could be dropped.
    /// </summary>
    public IEnumerable<string> GetUnusedIndexes(TimeSpan inactivityThreshold)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var unused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, usage) in _indexUsage)
            {
                if (now - usage.LastUsed > inactivityThreshold)
                {
                    unused.Add(name);
                }
            }

            foreach (var (name, health) in _indexHealth)
            {
                var lastUsed = health.LastUsedUtc ?? DateTime.MinValue;
                if (now - lastUsed > inactivityThreshold)
                {
                    unused.Add(name);
                }
            }

            return unused.ToList();
        }
    }

    /// <summary>
    /// Records measured health for one index (live/deleted entries and fragmentation percent).
    /// </summary>
    /// <param name="indexName">The index name.</param>
    /// <param name="liveEntries">Number of live index entries.</param>
    /// <param name="deletedEntries">Number of deleted/stale index entries.</param>
    /// <param name="fragmentationPercent">Measured fragmentation percent (0..100).</param>
    /// <param name="lastUsedUtc">Last UTC use, or null when unused.</param>
    public void RecordIndexHealth(
        string indexName,
        long liveEntries,
        long deletedEntries,
        double fragmentationPercent,
        DateTime? lastUsedUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentOutOfRangeException.ThrowIfNegative(liveEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(deletedEntries);

        lock (_lock)
        {
            _indexHealth[indexName] = new IndexHealthSnapshot
            {
                IndexName = indexName,
                LiveEntries = liveEntries,
                DeletedEntries = deletedEntries,
                FragmentationPercent = Math.Clamp(fragmentationPercent, 0, 100),
                LastUsedUtc = lastUsedUtc,
            };
        }
    }

    /// <summary>Gets all recorded index health snapshots.</summary>
    public IEnumerable<IndexHealthSnapshot> GetAllIndexHealth()
    {
        lock (_lock)
        {
            return _indexHealth.Values.ToList();
        }
    }

    /// <summary>
    /// Plans optional index maintenance from measured health and usage. Rebuild candidates are reported only when
    /// <see cref="AdaptiveIndexOptions.AutoRebuildIndexes"/> is enabled; unused indexes are always reported, and drop
    /// candidates only when <see cref="AdaptiveIndexOptions.AutoDropUnusedIndexes"/> is enabled. Default options
    /// produce no rebuild or drop candidates.
    /// </summary>
    /// <param name="inactivityThreshold">Optional activity window override for unused-index reporting.</param>
    /// <returns>The maintenance plan; it is a report and never mutates indexes.</returns>
    public IndexMaintenancePlan PlanMaintenance(TimeSpan? inactivityThreshold = null)
    {
        var window = inactivityThreshold ?? _options.InactivityThreshold;
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var rebuild = _options.AutoRebuildIndexes
                ? _indexHealth.Values
                    .Where(h => h.FragmentationPercent >= _options.IndexFragmentationThreshold ||
                                h.DeletedRatio >= _options.IndexDeleteRatioThreshold)
                    .Select(h => h.IndexName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];

            var unused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, usage) in _indexUsage)
            {
                if (now - usage.LastUsed > window)
                {
                    unused.Add(name);
                }
            }

            foreach (var (name, health) in _indexHealth)
            {
                if (now - (health.LastUsedUtc ?? DateTime.MinValue) > window)
                {
                    unused.Add(name);
                }
            }

            var unusedList = unused.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
            var drops = _options.AutoDropUnusedIndexes ? unusedList.ToList() : [];
            return new IndexMaintenancePlan
            {
                RebuildCandidates = rebuild,
                UnusedIndexes = unusedList,
                DropCandidates = drops,
            };
        }
    }

    /// <summary>
    /// Executes a previously planned maintenance report. Rebuild/drop callbacks are only invoked when the corresponding
    /// option is explicitly enabled; no index is ever created or dropped implicitly.
    /// </summary>
    /// <param name="plan">The plan to execute.</param>
    /// <param name="rebuildIndex">Callback that rebuilds one index by name.</param>
    /// <param name="dropIndex">Callback that drops one index by name.</param>
    /// <returns>The number of rebuild and drop callbacks invoked.</returns>
    public (int Rebuilt, int Dropped) ExecuteMaintenancePlan(
        IndexMaintenancePlan plan,
        Action<string>? rebuildIndex = null,
        Action<string>? dropIndex = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_options.AutoRebuildIndexes && rebuildIndex is not null)
        {
            foreach (var indexName in plan.RebuildCandidates)
            {
                rebuildIndex(indexName);
            }
        }

        var dropped = 0;
        if (_options.AutoDropUnusedIndexes && dropIndex is not null)
        {
            foreach (var indexName in plan.DropCandidates)
            {
                dropIndex(indexName);
                dropped++;
            }
        }

        return (_options.AutoRebuildIndexes ? plan.RebuildCandidates.Count : 0, dropped);
    }

    /// <summary>
    /// Marks an index as auto-created.
    /// </summary>
    public void MarkIndexCreated(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        lock (_lock)
        {
            _createdIndexes.Add(indexName);
        }
    }

    /// <summary>
    /// Gets index usage statistics.
    /// </summary>
    public IndexUsageStats? GetIndexUsage(string indexName)
    {
        lock (_lock)
        {
            return _indexUsage.TryGetValue(indexName, out var stats) ? stats : null;
        }
    }

    /// <summary>
    /// Gets all index usage statistics.
    /// </summary>
    public IEnumerable<IndexUsageStats> GetAllIndexUsage()
    {
        lock (_lock)
        {
            return _indexUsage.Values.ToList();
        }
    }

    /// <summary>
    /// Clears query patterns older than the specified age.
    /// </summary>
    public int CleanupOldPatterns(TimeSpan maxAge)
    {
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow - maxAge;
            var toRemove = _queryPatterns
                .Where(kvp => kvp.Value.LastExecuted < cutoff)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in toRemove)
            {
                _queryPatterns.Remove(key);
            }

            return toRemove.Count;
        }
    }

    /// <summary>
    /// Gets summary statistics.
    /// </summary>
    public AdaptiveIndexStats GetStats()
    {
        lock (_lock)
        {
            return new AdaptiveIndexStats
            {
                TotalQueryPatterns = _queryPatterns.Count,
                TotalIndexesCreated = _createdIndexes.Count,
                TotalIndexesTracked = _indexUsage.Count,
                MostFrequentPattern = _queryPatterns.Values
                    .OrderByDescending(p => p.ExecutionCount)
                    .FirstOrDefault(),
                MostUsedIndex = _indexUsage.Values
                    .OrderByDescending(s => s.UsageCount)
                    .FirstOrDefault()
            };
        }
    }

    // Private helpers

    private static string GeneratePatternKey(string tableName, List<string> columns, string? whereClause)
    {
        var columnKey = string.Join(",", columns.OrderBy(c => c));
        var whereKey = whereClause ?? "NONE";
        return $"{tableName}:{columnKey}:{whereKey}";
    }

    private static string GenerateIndexName(string tableName, List<string> columns)
    {
        var columnNames = string.Join("_", columns.Take(3)); // Limit to 3 columns
        return $"idx_auto_{tableName}_{columnNames}";
    }

    private static int CalculatePriority(QueryPattern pattern)
    {
        // Higher execution count = higher priority
        // Recent queries = higher priority
        var recencyBonus = (DateTime.UtcNow - pattern.LastExecuted).TotalHours < 1 ? 10 : 0;
        return pattern.ExecutionCount + recencyBonus;
    }

    private static string EstimateImpact(QueryPattern pattern)
    {
        return pattern.ExecutionCount switch
        {
            > 1000 => "High",
            > 100 => "Medium",
            _ => "Low"
        };
    }

    /// <summary>
    /// Disposes the manager.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;

        lock (_lock)
        {
            _queryPatterns.Clear();
            _indexUsage.Clear();
            _indexHealth.Clear();
            _createdIndexes.Clear();
        }

        _disposed = true;
    }
}

/// <summary>
/// Query pattern tracking.
/// </summary>
public sealed class QueryPattern
{
    /// <summary>Table name.</summary>
    public required string TableName { get; init; }

    /// <summary>Columns accessed.</summary>
    public required List<string> Columns { get; init; }

    /// <summary>WHERE clause pattern.</summary>
    public string? WhereClause { get; init; }

    /// <summary>Number of times executed.</summary>
    public int ExecutionCount { get; set; }

    /// <summary>Last execution time.</summary>
    public DateTime LastExecuted { get; set; }
}

/// <summary>
/// Index usage statistics.
/// </summary>
public sealed class IndexUsageStats
{
    /// <summary>Index name.</summary>
    public required string IndexName { get; init; }

    /// <summary>Number of times used.</summary>
    public int UsageCount { get; set; }

    /// <summary>Total rows scanned.</summary>
    public long TotalRowsScanned { get; set; }

    /// <summary>Total execution time.</summary>
    public TimeSpan TotalExecutionTime { get; set; }

    /// <summary>Last usage time.</summary>
    public DateTime LastUsed { get; set; }

    /// <summary>Average rows per query.</summary>
    public double AverageRowsPerQuery => UsageCount > 0 ? (double)TotalRowsScanned / UsageCount : 0;

    /// <summary>Average execution time.</summary>
    public TimeSpan AverageExecutionTime => UsageCount > 0
        ? TimeSpan.FromMilliseconds(TotalExecutionTime.TotalMilliseconds / UsageCount)
        : TimeSpan.Zero;
}

/// <summary>
/// Index recommendation.
/// </summary>
public sealed record IndexRecommendation
{
    /// <summary>Recommended index name.</summary>
    public required string IndexName { get; init; }

    /// <summary>Table name.</summary>
    public required string TableName { get; init; }

    /// <summary>Columns to index.</summary>
    public required List<string> Columns { get; init; }

    /// <summary>Optional WHERE clause for partial index.</summary>
    public string? WhereClause { get; init; }

    /// <summary>Reason for recommendation.</summary>
    public required string Reason { get; init; }

    /// <summary>Priority (higher = more important).</summary>
    public required int Priority { get; init; }

    /// <summary>Estimated impact.</summary>
    public required string EstimatedImpact { get; init; }
}

/// <summary>
/// Adaptive index statistics.
/// </summary>
public sealed record AdaptiveIndexStats
{
    /// <summary>Total query patterns tracked.</summary>
    public required int TotalQueryPatterns { get; init; }

    /// <summary>Total indexes created automatically.</summary>
    public required int TotalIndexesCreated { get; init; }

    /// <summary>Total indexes being tracked.</summary>
    public required int TotalIndexesTracked { get; init; }

    /// <summary>Most frequent query pattern.</summary>
    public QueryPattern? MostFrequentPattern { get; init; }

    /// <summary>Most used index.</summary>
    public IndexUsageStats? MostUsedIndex { get; init; }
}

/// <summary>
/// Measured health of one index for the optional maintenance policy.
/// </summary>
public sealed record IndexHealthSnapshot
{
    /// <summary>Gets the index name.</summary>
    public required string IndexName { get; init; }

    /// <summary>Gets the number of live entries.</summary>
    public long LiveEntries { get; init; }

    /// <summary>Gets the number of deleted or stale entries.</summary>
    public long DeletedEntries { get; init; }

    /// <summary>Gets deleted entries divided by total entries, or zero when empty.</summary>
    public double DeletedRatio
    {
        get
        {
            var total = LiveEntries + DeletedEntries;
            return total > 0 ? (double)DeletedEntries / total : 0;
        }
    }

    /// <summary>Gets measured fragmentation percent (0..100).</summary>
    public double FragmentationPercent { get; init; }

    /// <summary>Gets last use time, or null when unused.</summary>
    public DateTime? LastUsedUtc { get; init; }
}

/// <summary>
/// A report-only index maintenance plan. Never mutates indexes by itself.
/// </summary>
public sealed record IndexMaintenancePlan
{
    /// <summary>Gets index names that crossed the measured health thresholds and are eligible for rebuild.</summary>
    public required IReadOnlyList<string> RebuildCandidates { get; init; }

    /// <summary>Gets indexes that appear unused beyond the activity window.</summary>
    public required IReadOnlyList<string> UnusedIndexes { get; init; }

    /// <summary>Gets indexes eligible for drop when <see cref="AdaptiveIndexOptions.AutoDropUnusedIndexes"/> is enabled.</summary>
    public required IReadOnlyList<string> DropCandidates { get; init; }

    /// <summary>Gets whether the plan carries any action.</summary>
    public bool HasActions => RebuildCandidates.Count > 0 || DropCandidates.Count > 0;
}

/// <summary>
/// Options for adaptive indexing.
/// </summary>
public sealed record AdaptiveIndexOptions
{
    /// <summary>Minimum executions before recommending an index.</summary>
    public int MinExecutionCountForRecommendation { get; init; } = 10;

    /// <summary>Auto-create indexes when threshold is met.</summary>
    public bool AutoCreateIndexes { get; init; }

    /// <summary>Auto-drop unused indexes. Off by default.</summary>
    public bool AutoDropUnusedIndexes { get; init; }

    /// <summary>Auto-rebuild indexes whose measured health crossed a threshold. Off by default.</summary>
    public bool AutoRebuildIndexes { get; init; }

    /// <summary>Fragmentation percent threshold for a rebuild candidate.</summary>
    public double IndexFragmentationThreshold { get; init; } = 30;

    /// <summary>Deleted-entry ratio threshold for a rebuild candidate.</summary>
    public double IndexDeleteRatioThreshold { get; init; } = 0.25;

    /// <summary>Inactivity threshold for dropping indexes.</summary>
    public TimeSpan InactivityThreshold { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Default options.</summary>
    public static AdaptiveIndexOptions Default => new()
    {
        MinExecutionCountForRecommendation = 10,
        AutoCreateIndexes = false,
        AutoDropUnusedIndexes = false,
        AutoRebuildIndexes = false
    };
}
