// <copyright file="TsqlDifferentialProbeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using Xunit;

/// <summary>
/// Runs the checked-in T-SQL differential probe cases (tests/Probes/Tsql/probes.json) against SharpCoreDB's T-SQL
/// profile. The expected rows are the normalised SQL Server answers; scripts/run-tsql-probe.ps1 re-runs them against
/// a disposable SQL Server container.
/// </summary>
public sealed class TsqlDifferentialProbeTests
{
    [Fact]
    public void TsqlDifferentialProbes_MatchCheckedInSqlServerExpectedRows()
    {
        var failures = DialectProbeTestRunner.RunWithFreshFactory(
            "tests/Probes/Tsql/probes.json", SqlDialectKind.TSql);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
