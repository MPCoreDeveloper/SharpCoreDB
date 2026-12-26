// <copyright file="IndexRedundancy.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Interfaces;

/// <summary>
/// One redundancy advice row of <c>information_schema.index_redundancy</c> (issue #933).
/// </summary>
/// <param name="IndexName">The redundant index.</param>
/// <param name="IndexColumns">Its key columns, comma-joined in declaration order.</param>
/// <param name="RedundantWith">The index that already serves it (the key's index name for a primary-key advice).</param>
/// <param name="Reason">One of <c>PRIMARY KEY</c>, <c>DUPLICATE</c>, <c>LEADING PREFIX</c>, <c>SUBSET</c>.</param>
internal sealed record IndexRedundancyAdvice(string IndexName, string IndexColumns, string RedundantWith, string Reason);

/// <summary>
/// The redundancy rules of issue #933, a pure function over the catalogue (<see cref="IndexCatalog.DescribeWithKey"/>).
/// <para>
/// The rules are advice, never an automatic drop. An index whose key columns are a leading prefix of another index's key
/// columns — or of the primary key's — is redundant when it is not unique: the wider index serves every lookup it
/// serves. An index whose key columns are a subset of another index's with the same leading column is redundant by the
/// same argument. A <c>UNIQUE</c> index is only redundant with an index that already enforces the same key columns,
/// because dropping it would drop a constraint. Vector indexes are not analysed.
/// </para>
/// </summary>
internal static class IndexRedundancy
{
    /// <summary>The primary key's own index already serves the index.</summary>
    internal const string ReasonPrimaryKey = "PRIMARY KEY";

    /// <summary>Another index indexes the same key columns (for unique indexes: enforces the same constraint).</summary>
    internal const string ReasonDuplicate = "DUPLICATE";

    /// <summary>The key columns are a strict leading prefix of another index's key columns.</summary>
    internal const string ReasonLeadingPrefix = "LEADING PREFIX";

    /// <summary>The key columns are a subset of another index's key columns with the same leading column.</summary>
    internal const string ReasonSubset = "SUBSET";

    /// <summary>Analyses one table's catalogue and returns one advice per redundant index.</summary>
    /// <param name="table">The table to analyse; <see langword="null"/> yields no advice.</param>
    /// <returns>The advice rows, in catalogue order of the redundant index.</returns>
    internal static List<IndexRedundancyAdvice> Analyze(ITable? table)
    {
        var advices = new List<IndexRedundancyAdvice>();
        if (table is null)
        {
            return advices;
        }

        var indexes = Describe(table);
        for (int i = 0; i < indexes.Count; i++)
        {
            var candidate = indexes[i];
            if (candidate.IsPrimaryKey || candidate.IsVector)
            {
                continue;
            }

            var advice = FindAdvice(indexes, i);
            if (advice is not null)
            {
                advices.Add(new IndexRedundancyAdvice(
                    candidate.Name, string.Join(",", candidate.Columns), advice.Value.Other, advice.Value.Reason));
            }
        }

        return advices;
    }

    /// <summary>Groups the catalogue rows by index name, keeping the key's index first and the declaration order.</summary>
    private static List<IndexEntry> Describe(ITable table)
    {
        var indexes = new List<IndexEntry>();
        var byName = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (indexName, columnName, indexType, isUnique, isPrimaryKey) in IndexCatalog.DescribeWithKey(table))
        {
            if (string.IsNullOrWhiteSpace(indexName) || string.IsNullOrEmpty(columnName))
            {
                continue;
            }

            if (!byName.TryGetValue(indexName, out var entry))
            {
                entry = new IndexEntry(indexName, [], isUnique, isPrimaryKey, IsVectorIndex(indexType, isPrimaryKey));
                byName[indexName] = entry;
                indexes.Add(entry);
            }

            entry.Columns.Add(columnName);
        }

        return indexes;
    }

    /// <summary>A vector index is described by its algorithm name, never by HASH/BTREE.</summary>
    private static bool IsVectorIndex(string indexType, bool isPrimaryKey) =>
        !isPrimaryKey &&
        !indexType.Equals(PersistedIndexDto.HashKind, StringComparison.OrdinalIgnoreCase) &&
        !indexType.Equals(PersistedIndexDto.BTreeKind, StringComparison.OrdinalIgnoreCase);

    private static (string Other, string Reason)? FindAdvice(List<IndexEntry> indexes, int candidateIndex)
    {
        var candidate = indexes[candidateIndex];
        (string Other, string Reason)? best = null;
        int bestRank = 0;
        for (int j = 0; j < indexes.Count; j++)
        {
            if (j == candidateIndex)
            {
                continue;
            }

            var other = indexes[j];
            if (other.IsVector)
            {
                continue;
            }

            var classified = Classify(candidate, candidateIndex, other, j);
            if (classified is { } rank && rank.Rank > bestRank)
            {
                bestRank = rank.Rank;
                best = (other.Name, rank.Reason);
            }
        }

        return best;
    }

    private static (int Rank, string Reason)? Classify(IndexEntry candidate, int candidateIndex, IndexEntry other, int otherIndex)
    {
        if (ColumnsEqual(candidate.Columns, other.Columns))
        {
            // Equal key columns. A unique index is redundant only with another unique index on the same columns (the
            // same constraint), and only the later declaration is the duplicate. A non-unique index adds nothing beside
            // a unique index on the same columns — the key's own index included — and among two non-unique indexes the
            // later declaration is the duplicate.
            if (candidate.IsUnique)
            {
                return other.IsUnique && otherIndex < candidateIndex
                    ? (other.IsPrimaryKey ? (4, ReasonPrimaryKey) : (3, ReasonDuplicate))
                    : null;
            }

            if (other.IsUnique)
            {
                return other.IsPrimaryKey ? (4, ReasonPrimaryKey) : (3, ReasonDuplicate);
            }

            return otherIndex < candidateIndex ? (3, ReasonDuplicate) : null;
        }

        // A unique index on a leading prefix of another index is not redundant: it enforces a uniqueness the wider
        // index does not.
        if (candidate.IsUnique)
        {
            return null;
        }

        if (candidate.Columns.Count < other.Columns.Count && IsLeadingPrefix(candidate.Columns, other.Columns))
        {
            return other.IsPrimaryKey ? (4, ReasonPrimaryKey) : (2, ReasonLeadingPrefix);
        }

        if (candidate.Columns.Count < other.Columns.Count &&
            candidate.Columns[0].Equals(other.Columns[0], StringComparison.OrdinalIgnoreCase) &&
            IsSubset(candidate.Columns, other.Columns))
        {
            return (1, ReasonSubset);
        }

        return null;
    }

    private static bool ColumnsEqual(List<string> left, List<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!left[i].Equals(right[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLeadingPrefix(List<string> prefix, List<string> columns)
    {
        if (prefix.Count >= columns.Count)
        {
            return false;
        }

        for (int i = 0; i < prefix.Count; i++)
        {
            if (!prefix[i].Equals(columns[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSubset(List<string> subset, List<string> columns)
    {
        foreach (var column in subset)
        {
            if (!columns.Exists(existing => existing.Equals(column, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>One catalogue index as the analyser needs it: name, key columns, uniqueness, origin.</summary>
    private sealed class IndexEntry(string name, List<string> columns, bool isUnique, bool isPrimaryKey, bool isVector)
    {
        internal string Name { get; } = name;

        internal List<string> Columns { get; } = columns;

        internal bool IsUnique { get; } = isUnique;

        internal bool IsPrimaryKey { get; } = isPrimaryKey;

        internal bool IsVector { get; } = isVector;
    }
}
