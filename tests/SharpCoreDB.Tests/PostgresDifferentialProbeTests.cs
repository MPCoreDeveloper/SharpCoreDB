// <copyright file="PostgresDifferentialProbeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using Xunit;

/// <summary>
/// Runs the checked-in PostgreSQL differential probe cases (tests/Probes/Postgres/probes.json) against SharpCoreDB's
/// PostgreSQL profile. The expected rows were normalised from a real PostgreSQL instance; scripts/run-postgres-probe.ps1
/// re-runs the same cases against a Docker PostgreSQL container.
/// </summary>
public sealed class PostgresDifferentialProbeTests
{
    [Fact]
    public void PostgresDifferentialProbes_MatchCheckedInPostgresExpectedRows()
    {
        var failures = DialectProbeTestRunner.RunWithFreshFactory(
            "tests/Probes/Postgres/probes.json", SqlDialectKind.Postgres);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
