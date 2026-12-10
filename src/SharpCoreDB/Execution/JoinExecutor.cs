// <copyright file="JoinExecutor.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Execution;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

/// <summary>
/// Iterator-based JOIN executor with streaming results.
/// HOT PATH - Zero-allocation, no LINQ, no async.
/// ✅ C# 15: Collection expressions, improved pattern matching, required properties.
/// 
/// Design:
/// - Hash joins with fallback to nested loop joins
/// - Iterator pattern (yield return) for streaming
/// - Avoids materializing full result sets
/// - Null-value handling for outer joins
/// 
/// Performance Targets:
/// - INNER JOIN: O(n + m) with hash join, O(n * m) nested loop fallback
/// - LEFT/RIGHT/FULL JOIN: O(n + m) with hash join
/// - Memory: Only hash table for smaller input side
/// - No intermediate collections for result rows
/// 
/// Join Types Supported:
/// - INNER JOIN: Only matched rows
/// - LEFT OUTER JOIN: All left rows + matched right rows (nulls for unmatched)
/// - RIGHT OUTER JOIN: All right rows + matched left rows (nulls for unmatched)
/// - FULL OUTER JOIN: All rows from both sides (nulls for unmatched)
/// - CROSS JOIN: Cartesian product
/// </summary>
public static class JoinExecutor
{
    private const int HashJoinThreshold = int.MaxValue; // Disable hash join until key hashing is implemented

    #region Public API

    /// <summary>
    /// Executes an INNER JOIN between two table result sets.
    /// Returns only rows where join condition matches.
    /// </summary>
    /// <param name="leftRows">Left table rows.</param>
    /// <param name="rightRows">Right table rows.</param>
    /// <param name="leftAlias">Left table alias for column prefixing.</param>
    /// <param name="rightAlias">Right table alias for column prefixing.</param>
    /// <param name="onCondition">Join condition evaluator.</param>
    /// <returns>Streaming iterator of joined rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static IEnumerable<Dictionary<string, object>> ExecuteInnerJoin(
        IEnumerable<Dictionary<string, object>> leftRows,
        IEnumerable<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition)
    {
        var leftList = leftRows as List<Dictionary<string, object>> ?? leftRows.ToList();
        var rightList = rightRows as List<Dictionary<string, object>> ?? rightRows.ToList();

        // Choose join strategy based on dataset size
        return leftList.Count > HashJoinThreshold || rightList.Count > HashJoinThreshold
            ? ExecuteHashJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Inner)
            : ExecuteNestedLoopJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Inner);
    }

    /// <summary>
    /// Executes a LEFT OUTER JOIN between two table result sets.
    /// Returns all left rows + matched right rows (nulls for unmatched right).
    /// </summary>
    /// <param name="leftRows">Left table rows.</param>
    /// <param name="rightRows">Right table rows.</param>
    /// <param name="leftAlias">Left table alias for column prefixing.</param>
    /// <param name="rightAlias">Right table alias for column prefixing.</param>
    /// <param name="onCondition">Join condition evaluator.</param>
    /// <param name="rightColumns">
    /// The right side's column names, used to emit NULL placeholders when the right side has <b>no rows at all</b>: without
    /// them an empty right table produces left-only rows, and a projection of <c>right_alias.column</c> then resolves to
    /// nothing instead of to <c>NULL</c> (the SQLite answer). <see cref="Services.AstExecutor"/> already carries this for the
    /// derived-table path; this is the same rule for the legacy join path.
    /// </param>
    /// <returns>Streaming iterator of joined rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static IEnumerable<Dictionary<string, object>> ExecuteLeftJoin(
        IEnumerable<Dictionary<string, object>> leftRows,
        IEnumerable<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition,
        IReadOnlyList<string>? rightColumns = null)
    {
        var leftList = leftRows as List<Dictionary<string, object>> ?? leftRows.ToList();
        var rightList = rightRows as List<Dictionary<string, object>> ?? rightRows.ToList();

        return leftList.Count > HashJoinThreshold || rightList.Count > HashJoinThreshold
            ? ExecuteHashJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Left, leftColumns: null, rightColumns)
            : ExecuteNestedLoopJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Left, leftColumns: null, rightColumns);
    }

    /// <summary>
    /// Executes a RIGHT OUTER JOIN between two table result sets.
    /// Returns all right rows + matched left rows (nulls for unmatched left).
    /// </summary>
    /// <param name="leftRows">Left table rows.</param>
    /// <param name="rightRows">Right table rows.</param>
    /// <param name="leftAlias">Left table alias for column prefixing.</param>
    /// <param name="rightAlias">Right table alias for column prefixing.</param>
    /// <param name="onCondition">Join condition evaluator.</param>
    /// <param name="leftColumns">The left side's column names, for NULL placeholders when the left side has no rows.</param>
    /// <returns>Streaming iterator of joined rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static IEnumerable<Dictionary<string, object>> ExecuteRightJoin(
        IEnumerable<Dictionary<string, object>> leftRows,
        IEnumerable<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition,
        IReadOnlyList<string>? leftColumns = null)
    {
        var leftList = leftRows as List<Dictionary<string, object>> ?? leftRows.ToList();
        var rightList = rightRows as List<Dictionary<string, object>> ?? rightRows.ToList();

        return leftList.Count > HashJoinThreshold || rightList.Count > HashJoinThreshold
            ? ExecuteHashJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Right, leftColumns)
            : ExecuteNestedLoopJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Right, leftColumns);
    }

    /// <summary>
    /// Executes a FULL OUTER JOIN between two table result sets.
    /// Returns all rows from both sides (nulls for unmatched).
    /// </summary>
    /// <param name="leftRows">Left table rows.</param>
    /// <param name="rightRows">Right table rows.</param>
    /// <param name="leftAlias">Left table alias for column prefixing.</param>
    /// <param name="rightAlias">Right table alias for column prefixing.</param>
    /// <param name="onCondition">Join condition evaluator.</param>
    /// <param name="leftColumns">The left side's column names, for NULL placeholders when the left side has no rows.</param>
    /// <param name="rightColumns">The right side's column names, for NULL placeholders when the right side has no rows.</param>
    /// <returns>Streaming iterator of joined rows.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static IEnumerable<Dictionary<string, object>> ExecuteFullJoin(
        IEnumerable<Dictionary<string, object>> leftRows,
        IEnumerable<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition,
        IReadOnlyList<string>? leftColumns = null,
        IReadOnlyList<string>? rightColumns = null)
    {
        var leftList = leftRows as List<Dictionary<string, object>> ?? leftRows.ToList();
        var rightList = rightRows as List<Dictionary<string, object>> ?? rightRows.ToList();

        return leftList.Count > HashJoinThreshold || rightList.Count > HashJoinThreshold
            ? ExecuteHashJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Full, leftColumns, rightColumns)
            : ExecuteNestedLoopJoin(leftList, rightList, leftAlias, rightAlias, onCondition, JoinType.Full, leftColumns, rightColumns);
    }

    /// <summary>
    /// Executes a CROSS JOIN (Cartesian product) between two table result sets.
    /// Returns all combinations of left and right rows.
    /// ✅ UPDATED: Pass sample rows to MergeRows for consistency
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static IEnumerable<Dictionary<string, object>> ExecuteCrossJoin(
        IEnumerable<Dictionary<string, object>> leftRows,
        IEnumerable<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias)
    {
        var leftList = leftRows as List<Dictionary<string, object>> ?? leftRows.ToList();
        var rightList = rightRows as List<Dictionary<string, object>> ?? rightRows.ToList();
        
        var sampleLeft = leftList.Count > 0 ? leftList[0] : null;
        var sampleRight = rightList.Count > 0 ? rightList[0] : null;
        
        foreach (var leftRow in leftList)
        {
            foreach (var rightRow in rightList)
            {
                yield return MergeRows(leftRow, rightRow, leftAlias, rightAlias, sampleLeft, sampleRight, null, null);
            }
        }
    }

    #endregion

    #region Hash Join Implementation

    /// <summary>
    /// Executes hash join algorithm.
    /// Build phase: Create hash table from smaller input.
    /// Probe phase: Stream larger input and lookup matches.
    /// ✅ CRITICAL FIX: Pass sample rows to MergeRows for NULL column generation
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static IEnumerable<Dictionary<string, object>> ExecuteHashJoin(
        List<Dictionary<string, object>> leftRows,
        List<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition,
        JoinType joinType,
        IReadOnlyList<string>? leftColumns = null,
        IReadOnlyList<string>? rightColumns = null)
    {
        // Determine build/probe sides (smaller table for hash build)
        bool buildLeft = leftRows.Count <= rightRows.Count;
        var buildSide = buildLeft ? leftRows : rightRows;
        var probeSide = buildLeft ? rightRows : leftRows;

        // ✅ Get sample rows for NULL placeholder generation
        var sampleLeftRow = leftRows.Count > 0 ? leftRows[0] : null;
        var sampleRightRow = rightRows.Count > 0 ? rightRows[0] : null;

        // Build hash table (group by hash of row for equality)
        var hashTable = new Dictionary<int, List<Dictionary<string, object>>>();
        HashSet<Dictionary<string, object>> matchedBuildRows = [];
        HashSet<Dictionary<string, object>> matchedProbeRows = [];

        foreach (var row in buildSide)
        {
            int hash = ComputeRowHash(row);
            if (!hashTable.TryGetValue(hash, out var bucket))
            {
                bucket = [];
                hashTable[hash] = bucket;
            }
            bucket.Add(row);
        }

        // Probe phase
        foreach (var probeRow in probeSide)
        {
            int hash = ComputeRowHash(probeRow);
            bool foundMatch = false;

            if (hashTable.TryGetValue(hash, out var bucket))
            {
                foreach (var buildRow in bucket)
                {
                    var leftRow = buildLeft ? buildRow : probeRow;
                    var rightRow = buildLeft ? probeRow : buildRow;

                    if (onCondition(leftRow, rightRow))
                    {
                        foundMatch = true;
                        matchedBuildRows.Add(buildRow);
                        matchedProbeRows.Add(probeRow);
                        yield return MergeRows(leftRow, rightRow, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
                    }
                }
            }

            // LEFT/FULL JOIN: Emit unmatched probe rows if probing right side
            if (!foundMatch && (joinType is JoinType.Left or JoinType.Full) && !buildLeft)
            {
                yield return MergeRows(probeRow, null, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
            }

            // RIGHT/FULL JOIN: Emit unmatched probe rows if probing left side
            if (!foundMatch && (joinType is JoinType.Right or JoinType.Full) && buildLeft)
            {
                yield return MergeRows(null, probeRow, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
            }
        }

        // LEFT/FULL JOIN: Emit unmatched build rows if building left side
        if ((joinType is JoinType.Left or JoinType.Full) && buildLeft)
        {
            foreach (var buildRow in buildSide)
            {
                if (!matchedBuildRows.Contains(buildRow))
                {
                    yield return MergeRows(buildRow, null, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
                }
            }
        }

        // RIGHT/FULL JOIN: Emit unmatched build rows if building right side
        if ((joinType is JoinType.Right or JoinType.Full) && !buildLeft)
        {
            foreach (var buildRow in buildSide)
            {
                if (!matchedBuildRows.Contains(buildRow))
                {
                    yield return MergeRows(null, buildRow, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
                }
            }
        }
    }

    #endregion

    #region Nested Loop Join Implementation

    /// <summary>
    /// Executes nested loop join algorithm (fallback for small datasets).
    /// O(n * m) complexity but no memory overhead.
    /// ✅ CRITICAL FIX: Properly emit NULL columns for unmatched outer join rows
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static IEnumerable<Dictionary<string, object>> ExecuteNestedLoopJoin(
        List<Dictionary<string, object>> leftRows,
        List<Dictionary<string, object>> rightRows,
        string? leftAlias,
        string? rightAlias,
        Func<Dictionary<string, object>, Dictionary<string, object>, bool> onCondition,
        JoinType joinType,
        IReadOnlyList<string>? leftColumns = null,
        IReadOnlyList<string>? rightColumns = null)
    {
        HashSet<Dictionary<string, object>> matchedLeftRows = [];
        HashSet<Dictionary<string, object>> matchedRightRows = [];

        // ✅ Get sample rows to extract column structure for NULL placeholder generation
        var sampleLeftRow = leftRows.Count > 0 ? leftRows[0] : null;
        var sampleRightRow = rightRows.Count > 0 ? rightRows[0] : null;

        // Nested loop through both sides
        foreach (var leftRow in leftRows)
        {
            bool foundMatch = false;

            foreach (var rightRow in rightRows)
            {
                if (onCondition(leftRow, rightRow))
                {
                    foundMatch = true;
                    matchedLeftRows.Add(leftRow);
                    matchedRightRows.Add(rightRow);
                    yield return MergeRows(leftRow, rightRow, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
                }
            }

            // LEFT/FULL JOIN: Emit unmatched left rows with NULL placeholders for right columns
            if (!foundMatch && (joinType is JoinType.Left or JoinType.Full))
            {
                yield return MergeRows(leftRow, null, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
            }
        }

        // RIGHT/FULL JOIN: Emit unmatched right rows with NULL placeholders for left columns
        if (joinType is JoinType.Right or JoinType.Full)
        {
            foreach (var rightRow in rightRows)
            {
                if (!matchedRightRows.Contains(rightRow))
                {
                    yield return MergeRows(null, rightRow, leftAlias, rightAlias, sampleLeftRow, sampleRightRow, leftColumns, rightColumns);
                }
            }
        }
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Merges two rows into a single joined row.
    /// Handles null rows for outer joins by adding NULL placeholders.
    /// ✅ CRITICAL FIX: Add NULL columns for unmatched outer join rows
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Dictionary<string, object> MergeRows(
        Dictionary<string, object>? leftRow,
        Dictionary<string, object>? rightRow,
        string? leftAlias,
        string? rightAlias,
        Dictionary<string, object>? sampleLeftRow,
        Dictionary<string, object>? sampleRightRow,
        IReadOnlyList<string>? leftColumns,
        IReadOnlyList<string>? rightColumns)
    {
        Dictionary<string, object> result = [];

        // Add left columns
        if (leftRow is not null)
        {
            foreach (var (key, value) in leftRow)
            {
                string columnName = string.IsNullOrEmpty(leftAlias)
                    ? key
                    : $"{leftAlias}.{key}";
                result[columnName] = value;
            }
        }
        else if (sampleLeftRow is not null || leftColumns is not null)
        {
            // ✅ RIGHT/FULL JOIN: Add NULL placeholders for left table columns. The sample row is the usual source; when the
            // left side has no rows at all the declared columns answer instead, so an empty side still produces its keys.
            IEnumerable<string> leftKeys = sampleLeftRow is not null ? sampleLeftRow.Keys : leftColumns!;
            foreach (var key in leftKeys)
            {
                string columnName = string.IsNullOrEmpty(leftAlias)
                    ? key
                    : $"{leftAlias}.{key}";
                result[columnName] = DBNull.Value;
            }
        }

        // Add right columns
        if (rightRow is not null)
        {
            foreach (var (key, value) in rightRow)
            {
                string columnName = string.IsNullOrEmpty(rightAlias)
                    ? key
                    : $"{rightAlias}.{key}";
                result[columnName] = value;
            }
        }
        else if (sampleRightRow is not null || rightColumns is not null)
        {
            // ✅ LEFT/FULL JOIN: Add NULL placeholders for right table columns, from the sample row or — when the right side
            // has no rows at all — from its declared columns, so `v.title` is NULL instead of absent.
            IEnumerable<string> rightKeys = sampleRightRow is not null ? sampleRightRow.Keys : rightColumns!;
            foreach (var key in rightKeys)
            {
                string columnName = string.IsNullOrEmpty(rightAlias)
                    ? key
                    : $"{rightAlias}.{key}";
                result[columnName] = DBNull.Value;
            }
        }

        return result;
    }

    /// <summary>
    /// Computes a simple hash code for a row.
    /// In production, extract join key columns and hash only those.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeRowHash(Dictionary<string, object> row)
    {
        // Simple hash: XOR all column hashes
        // In production, extract join columns only
        int hash = 0;
        foreach (var kvp in row)
        {
            hash ^= kvp.Value?.GetHashCode() ?? 0;
        }
        return hash;
    }

    #endregion

    #region Types

    private enum JoinType
    {
        Inner,
        Left,
        Right,
        Full
    }

    #endregion
}
