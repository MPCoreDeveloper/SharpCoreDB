// <copyright file="SealedVectorIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs vector component.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// A serialized graph vector component, as a caller hands it to <see cref="ShardWriter.AddVectorGraph"/>.
/// </summary>
/// <remarks>
/// The bytes are opaque to the artifact layer — it seals and verifies them — but they are produced and
/// read by this package, so <see cref="SealedVectorIndex.FromBytes"/> can turn them back into a live
/// engine without a second package knowing the format.
/// </remarks>
public sealed record SealedVectorGraph
{
    /// <summary>Gets the engine id (<see cref="HnswIndex.EngineId"/> or <see cref="DiskAnnIndex.EngineId"/>).</summary>
    public required string EngineId { get; init; }

    /// <summary>Gets the serialized graph bytes.</summary>
    public required byte[] Bytes { get; init; }

    /// <summary>Gets the number of vectors the graph holds.</summary>
    public long Count { get; init; }

    /// <summary>Gets the vector dimensionality.</summary>
    public int Dimensions { get; init; }
}

/// <summary>
/// The dispatch between a sealed graph component and the engine that can answer from it.
/// </summary>
public static class SealedVectorIndex
{
    /// <summary>The envelope feature bit a sealed graph of this engine requires.</summary>
    /// <param name="engineId">The engine id.</param>
    /// <exception cref="ArtifactException">This package cannot serve that engine.</exception>
    public static string FeatureBitFor(string engineId) => engineId switch
    {
        HnswIndex.EngineId => ArtifactFeatures.Hnsw,
        DiskAnnIndex.EngineId => ArtifactFeatures.DiskAnn,
        _ => throw ArtifactException.Unsupported(
            $"engine '{engineId}' has no sealed graph component in this package"),
    };

    /// <summary>The manifest index type a sealed graph of this engine records.</summary>
    /// <param name="engineId">The engine id.</param>
    /// <exception cref="ArtifactException">This package cannot serve that engine.</exception>
    public static VectorIndexType IndexTypeFor(string engineId) => engineId switch
    {
        HnswIndex.EngineId => VectorIndexType.Hnsw,
        DiskAnnIndex.EngineId => VectorIndexType.DiskAnn,
        _ => throw ArtifactException.Unsupported(
            $"engine '{engineId}' has no sealed graph component in this package"),
    };

    /// <summary>Turn a sealed graph component back into a live index.</summary>
    /// <param name="engineId">The engine id the manifest recorded.</param>
    /// <param name="bytes">The component bytes.</param>
    /// <exception cref="ArtifactException">The engine is unknown, or the bytes are not its graph.</exception>
    public static IVectorIndex FromBytes(string engineId, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(engineId);
        ArgumentNullException.ThrowIfNull(bytes);

        return engineId switch
        {
            HnswIndex.EngineId => HnswPersistence.Deserialize(bytes),
            DiskAnnIndex.EngineId => DiskAnnIndex.FromGraphBytes(bytes),
            _ => throw ArtifactException.Unsupported(
                $"engine '{engineId}' has no sealed graph component in this package"),
        };
    }
}
