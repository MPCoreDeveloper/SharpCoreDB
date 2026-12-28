// <copyright file="DiskAnnQuantization.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

/// <summary>
/// The traversal index a <see cref="DiskAnnIndex"/> may keep over its float32 vectors (issue #966, spec 016
/// FR-016, plan §E8 step 1). The values and their manifest spellings are pinned: <c>none</c> is the default and
/// carries no manifest field at all, so an existing artifact keeps its id.
/// </summary>
public enum DiskAnnQuantization
{
    /// <summary>
    /// No quantization: the traversal computes the exact float32 distance, so the only approximation is which
    /// nodes the beam visits. The default, and the only value the engine had before issue #966.
    /// </summary>
    None = 0,

    /// <summary>
    /// Scalar quantization (<see cref="ScalarQuantizer"/>): one byte per dimension, a quarter of the float32
    /// traversal footprint. The graph then re-scores its best <see cref="DiskAnnConfig.RescoreDepth"/> candidates
    /// against the full-precision vectors.
    /// </summary>
    Scalar8 = 1,
}

/// <summary>Manifest spellings for <see cref="DiskAnnQuantization"/> (issue #966).</summary>
public static class DiskAnnQuantizationNames
{
    /// <summary>The manifest value of <see cref="DiskAnnQuantization.Scalar8"/>.</summary>
    public const string Scalar8 = "sq8";

    /// <summary>
    /// The manifest value of a quantization setting, or <see langword="null"/> for
    /// <see cref="DiskAnnQuantization.None"/> — the unquantized default writes no field, which is what keeps the
    /// artifact id of every build made before issue #966 unchanged.
    /// </summary>
    /// <param name="quantization">The configured traversal quantization.</param>
    /// <returns><c>"sq8"</c>, or <see langword="null"/> when nothing is quantized.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="quantization"/> is not a defined value.
    /// </exception>
    public static string? ToManifestName(this DiskAnnQuantization quantization) => quantization switch
    {
        DiskAnnQuantization.None => null,
        DiskAnnQuantization.Scalar8 => Scalar8,
        _ => throw new ArgumentOutOfRangeException(
            nameof(quantization),
            quantization,
            "quantization must be none or sq8"),
    };
}
