// <copyright file="DiskAnnConfig.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore/vector_diskann.rs GraphParams.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.Services;

/// <summary>
/// Configuration for DiskANN-style vector index (munarium-inspired).
/// Tunes a high-recall approximate nearest-neighbour search over a graph that is held <b>in memory</b>: the engine
/// has no disk-resident adjacency and no selective disk access (issue #967 corrected the earlier wording that claimed
/// it), so these knobs trade recall against latency and memory, not against I/O.
/// <para>
/// The same knobs are the <c>USING DISKANN ( key = value, … )</c> DDL parameter list (issue #960): the bounds are
/// checked by <see cref="DiskAnnParameters"/>, the one place that owns them, so a value the statement accepts can
/// never be refused here and a value this class refuses can never pass the statement.
/// </para>
/// </summary>
public sealed class DiskAnnConfig
{
    /// <summary>
    /// The default <see cref="TargetRecall"/> recorded in the manifest. Informational — see
    /// <see cref="TargetRecall"/>.
    /// </summary>
    public const double DefaultTargetRecall = 0.95;

    /// <summary>
    /// Maximum number of neighbors per node (similar to HNSW M).
    /// Higher values improve recall but increase graph size.
    /// Recommended: 20-100. Default: 32.
    /// </summary>
    public int MaxNeighbors { get; init; } = 32;

    /// <summary>
    /// Search list size during construction (efConstruction equivalent).
    /// Higher values produce better graph quality.
    /// Recommended: 100-500. Default: 200.
    /// </summary>
    public int ConstructionSearchListSize { get; init; } = 200;

    /// <summary>
    /// Query search list size (efSearch equivalent).
    /// Higher values improve recall at query time.
    /// Recommended: 50-400. Default: 100.
    /// </summary>
    public int QuerySearchListSize { get; init; } = 100;

    /// <summary>
    /// Vector dimensionality (must match all indexed vectors).
    /// </summary>
    public int Dimensions { get; init; }

    /// <summary>
    /// Distance function (Cosine, Euclidean, etc.).
    /// </summary>
    public DistanceFunction DistanceFunction { get; init; } = DistanceFunction.Cosine;

    /// <summary>
    /// Threshold for "good enough" recall during crossover testing.
    /// Used in tests to validate against exact flat index.
    /// <para>
    /// <b>Informational</b> (decided in issue #960): the value is validated, recorded in the artifact manifest and
    /// reported back — it does not drive a query-time beam or a build decision. The beam is <c>k</c> and
    /// <see cref="QuerySearchListSize"/>; the manifest records this value as a tuning target, not as a behaviour.
    /// </para>
    /// </summary>
    public double TargetRecall { get; init; } = DefaultTargetRecall;

    /// <summary>
    /// Vamana pruning diversity factor (the DiskANN paper's alpha). Values &gt; 1.0 keep
    /// longer-range edges and improve recall at a small build cost. Default: 1.2.
    /// </summary>
    public double Alpha { get; init; } = 1.2;

    /// <summary>
    /// Number of Vamana refinement passes over the whole set. The paper's default is 2; extra
    /// passes keep improving recall (more long-range links get re-evaluated against the grown
    /// graph) at a linear build cost, which is usually cheaper than raising
    /// <see cref="MaxNeighbors"/>. Default: 2.
    /// </summary>
    public int BuildPasses { get; init; } = 2;

    /// <summary>
    /// The traversal index the graph keeps over its vectors (issue #966). <see cref="DiskAnnQuantization.None"/>
    /// — the default — traverses the exact float32 distances and is what every build before issue #966 did.
    /// </summary>
    public DiskAnnQuantization Quantization { get; init; } = DiskAnnQuantization.None;

    /// <summary>
    /// How many of the traversal's best candidates are re-scored against the full-precision vectors before the
    /// answer is cut to k (issue #966). <c>0</c> — the default — re-scores nothing and is the only legal value
    /// when <see cref="Quantization"/> is <see cref="DiskAnnQuantization.None"/>, because an exact traversal has
    /// nothing to re-score. A query whose k exceeds the depth gets exact distances for the first
    /// <see cref="RescoreDepth"/> results and approximate ones after them.
    /// </summary>
    public int RescoreDepth { get; init; }

    /// <summary>The smallest <see cref="RescoreDepth"/>: no re-scoring at all.</summary>
    public const int MinRescoreDepth = 0;

    /// <summary>
    /// The largest <see cref="RescoreDepth"/>: the same ceiling a search list has
    /// (<see cref="DiskAnnParameters.MaxListSize"/>), since a depth past the beam can never be reached.
    /// </summary>
    public const int MaxRescoreDepth = DiskAnnParameters.MaxListSize;

    /// <summary>
    /// Validates configuration parameters against the bound table the DDL uses (issue #960), and the quantization
    /// knobs of issue #966, which have no DDL key yet.
    /// </summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Dimensions);

        ValidateQuantization(Quantization, RescoreDepth);

        // One bound table for the statement and the graph: DiskAnnParameters owns the numbers, so the two refusals
        // cannot drift apart.
        DiskAnnParameters.Validate(DiskAnnParameters.MaxNeighbors, MaxNeighbors);
        DiskAnnParameters.Validate(DiskAnnParameters.ConstructionListSize, ConstructionSearchListSize);
        DiskAnnParameters.Validate(DiskAnnParameters.QueryListSize, QuerySearchListSize);
        DiskAnnParameters.Validate(DiskAnnParameters.TargetRecall, TargetRecall);
        DiskAnnParameters.Validate(DiskAnnParameters.Alpha, Alpha);
        DiskAnnParameters.Validate(DiskAnnParameters.BuildPasses, BuildPasses);
    }

    /// <summary>
    /// Refuses a quantization setting the graph has no code for, a rescore depth outside
    /// <see cref="MinRescoreDepth"/>..<see cref="MaxRescoreDepth"/>, and a rescore depth with no quantizer to
    /// re-score (issue #966): the knob re-scores an approximate traversal, and an exact one has nothing to re-score,
    /// so accepting the value would silently promise a behaviour that does not exist.
    /// </summary>
    private static void ValidateQuantization(DiskAnnQuantization quantization, int rescoreDepth)
    {
        if (!Enum.IsDefined(quantization))
        {
            throw new ArgumentOutOfRangeException(
                nameof(quantization),
                quantization,
                "quantization must be none or sq8");
        }

        if (rescoreDepth < MinRescoreDepth || rescoreDepth > MaxRescoreDepth)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rescoreDepth),
                rescoreDepth,
                $"rescore_depth must be between {MinRescoreDepth} and {MaxRescoreDepth}");
        }

        if (quantization == DiskAnnQuantization.None && rescoreDepth != MinRescoreDepth)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rescoreDepth),
                rescoreDepth,
                "rescore_depth needs quantization = sq8: an exact traversal has no approximate distance to re-score");
        }
    }
    /// <summary>Default high-recall configuration (matches munarium diskann defaults).</summary>
    public static DiskAnnConfig Default(int dimensions) => new()
    {
        Dimensions = dimensions,
        MaxNeighbors = 32,
        ConstructionSearchListSize = 200,
        QuerySearchListSize = 100,
        TargetRecall = 0.95
    };

    /// <summary>Ultra-high recall configuration (slower but >98% recall).</summary>
    public static DiskAnnConfig HighRecall(int dimensions) => new()
    {
        Dimensions = dimensions,
        MaxNeighbors = 64,
        ConstructionSearchListSize = 400,
        QuerySearchListSize = 200,
        TargetRecall = 0.98
    };
}
