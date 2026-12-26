// <copyright file="TsqlDifferentialProbeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using Xunit;

/// <summary>
/// Runs the checked-in T-SQL differential probe cases (every <c>tests/Probes/Tsql/*.json</c> file) against
/// SharpCoreDB's T-SQL profile. Issue #935: each case runs on directory <b>and</b> single-file storage, a case may
/// expect an <c>error</c> substring instead of rows, and <c>reopen</c> closes and reopens the database between setup
/// and query. The expected rows are the normalised SQL Server answers; scripts/run-tsql-probe.ps1 re-runs the same
/// files against a disposable SQL Server container.
/// </summary>
public sealed class TsqlDifferentialProbeTests
{
    [Fact]
    public void TsqlDifferentialProbes_MatchCheckedInSqlServerExpectedRows()
    {
        var failures = DialectProbeTestRunner.RunWithFreshFactory(
            "tests/Probes/Tsql", SqlDialectKind.TSql);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
