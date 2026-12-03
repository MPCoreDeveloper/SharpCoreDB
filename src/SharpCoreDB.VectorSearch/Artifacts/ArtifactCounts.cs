// <copyright file="ArtifactCounts.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs Counts + ReaderRange.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// What a sealed artifact holds. Distinct from the v1 flat <c>Count</c>: a lexical-only artifact has
/// chunks and terms but no vectors, and vectors without dimensions (or the reverse) is a manifest
/// that contradicts itself.
/// </summary>
public sealed record ArtifactCounts
{
    /// <summary>Gets the number of chunks.</summary>
    public long Chunks { get; init; }

    /// <summary>Gets the number of source documents.</summary>
    public long Documents { get; init; }

    /// <summary>Gets the number of distinct indexed terms.</summary>
    public long Terms { get; init; }

    /// <summary>Gets the number of vectors, when the artifact has a vector leg.</summary>
    public long? Vectors { get; init; }

    /// <summary>Gets the vector dimensions, when the artifact has a vector leg.</summary>
    public int? Dimensions { get; init; }

    /// <summary>Counts for an in-memory vector index over <paramref name="count"/> vectors.</summary>
    public static ArtifactCounts ForVectorIndex(long count, int dimensions)
        => new() { Chunks = count, Documents = count, Terms = 0, Vectors = count, Dimensions = dimensions };
}

/// <summary>The format envelope a reader must support, and the features it must understand.</summary>
public sealed record ReaderRange
{
    /// <summary>Gets the minimum readable format version.</summary>
    public int MinVersion { get; init; } = 1;

    /// <summary>Gets the maximum readable format version.</summary>
    public int MaxVersion { get; init; } = 1;

    /// <summary>Gets the required feature bits; an unknown one is refused, never ignored.</summary>
    public IReadOnlyList<string> RequiredFeatures { get; init; } = [];

    /// <summary>The v1 reader envelope, with the given feature bits sorted and deduplicated.</summary>
    public static ReaderRange V1(params string[] requiredFeatures) => new()
    {
        MinVersion = 1,
        MaxVersion = 1,
        RequiredFeatures = requiredFeatures
            .Where(static f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray(),
    };
}
