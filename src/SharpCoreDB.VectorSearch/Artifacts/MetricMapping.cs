// <copyright file="MetricMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// The single mapping between the engine's <see cref="DistanceFunction"/> and the logical
/// <see cref="Metric"/> a build spec records.
/// </summary>
/// <remarks>
/// Two copies of this table is how an artifact ends up claiming a metric its bytes were not built for:
/// the in-memory manifest and the sealed manifest would disagree and nothing would notice. Kept
/// internal because it is a consistency rule, not a caller-facing choice.
/// </remarks>
internal static class MetricMapping
{
    /// <summary>The metric a spec records for an engine distance function.</summary>
    public static Metric ToMetric(DistanceFunction distanceFunction) => distanceFunction switch
    {
        DistanceFunction.Cosine => Metric.Cosine,
        DistanceFunction.Euclidean => Metric.L2,
        DistanceFunction.DotProduct => Metric.InnerProduct,
        _ => throw new ArgumentOutOfRangeException(nameof(distanceFunction), distanceFunction, "Unknown distance function"),
    };

    /// <summary>The engine distance function a spec's metric names.</summary>
    public static DistanceFunction ToDistanceFunction(Metric metric) => metric switch
    {
        Metric.Cosine => DistanceFunction.Cosine,
        Metric.L2 => DistanceFunction.Euclidean,
        Metric.InnerProduct => DistanceFunction.DotProduct,
        _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, "Unknown metric"),
    };
}
