// <copyright file="ArtifactComponentPaths.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs component paths.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// The fixed, artifact-relative paths a sealed artifact uses.
/// </summary>
/// <remarks>
/// One definition, referenced by the writer and the opener alike. A path spelled in two places is a
/// sealer and an opener that disagree about what was sealed, and the failure surfaces as "component
/// missing" long after the build that produced it.
/// </remarks>
public static class ArtifactComponentPaths
{
    /// <summary>The manifest itself; published last of all.</summary>
    public const string Manifest = "manifest.json";

    /// <summary>The canonical build spec the logical identity is derived from.</summary>
    public const string BuildSpec = "build-spec.canonical.json";

    /// <summary>The canonical artifact build plan the physical identity covers.</summary>
    public const string BuildPlan = "artifact-plan.canonical.json";

    /// <summary>The records JSON-Lines body.</summary>
    public const string RecordsBody = "records/chunks.bin";

    /// <summary>The fixed-width records offset index.</summary>
    public const string RecordsIndex = "records/chunks.idx";

    /// <summary>The exact flat vector component (ids + float32 rows).</summary>
    public const string FlatVector = "vector/flat.bin";

    /// <summary>A sealed graph vector component (HNSW or DiskANN: vectors + adjacency).</summary>
    public const string GraphVector = "vector/graph.bin";

    /// <summary>The lexical component; written from milestone M3 on.</summary>
    public const string Lexical = "lexical/index.bin";
}
