// <copyright file="ProjectionMetricsCollection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Projections.Tests;

using System.Diagnostics.Metrics;

/// <summary>
/// Serializes the tests that create meters named <see cref="OpenTelemetryProjectionMetrics.MeterName"/>.
/// A <see cref="MeterListener"/> observes every meter with that name process-wide, so a concurrent test
/// creating another instance publishes duplicate instruments and readings to the recorder.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProjectionMetricsCollection
{
    public const string Name = "ProjectionMetrics";
}
