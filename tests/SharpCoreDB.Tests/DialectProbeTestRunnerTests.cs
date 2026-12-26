// <copyright file="DialectProbeTestRunnerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.IO;
using Xunit;

/// <summary>
/// The probe harness itself (issue #935): a failing case must name the file, the case, the profile and the layout, an
/// <c>error</c> case must compare the message, and every case must run on directory and single-file storage. These
/// tests write a throw-away corpus and assert the runner's failure text, so the harness cannot silently stop checking.
/// </summary>
public sealed class DialectProbeTestRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ProbeRunner_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void Run_AnErrorCaseWithTheWrongSubstring_FailsNamingBothLayouts()
    {
        string probeDir = this.WriteCorpus("05-errors.json", """
            [
              { "name": "wrong_error", "setup": ["CREATE TABLE [t] ([id] INTEGER)"],
                "query": "SELECT * FROM [missing]", "error": "NO SUCH MESSAGE" }
            ]
            """);
        using var host = new DialectProfileTestHost("SCDB_ProbeRunnerA", "pra");

        var failures = DialectProbeTestRunner.Run(host.Factory, host.Root, probeDir, SqlDialectKind.TSql);

        Assert.Contains(failures, failure => failure.Contains(
            "05-errors/wrong_error [TSql, directory]: expected an error containing 'NO SUCH MESSAGE'",
            StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("[TSql, single-file]", StringComparison.Ordinal));
    }

    [Fact]
    public void Run_AMatchingErrorCase_ReportsNoFailure()
    {
        string probeDir = this.WriteCorpus("05-errors.json", """
            [
              { "name": "missing_table", "setup": ["CREATE TABLE [t] ([id] INTEGER)"],
                "query": "SELECT * FROM [missing]", "error": "Invalid object name 'missing'." }
            ]
            """);
        using var host = new DialectProfileTestHost("SCDB_ProbeRunnerB", "prb");

        var failures = DialectProbeTestRunner.Run(host.Factory, host.Root, probeDir, SqlDialectKind.TSql);

        Assert.Empty(failures);
    }

    [Fact]
    public void Run_AnErrorCaseThatSucceeds_ReportsThatItSucceeded()
    {
        string probeDir = this.WriteCorpus("05-errors.json", """
            [
              { "name": "not_an_error", "setup": [], "query": "SELECT 1 AS one", "error": "Invalid object name 'x'." }
            ]
            """);
        using var host = new DialectProfileTestHost("SCDB_ProbeRunnerC", "prc");

        var failures = DialectProbeTestRunner.Run(host.Factory, host.Root, probeDir, SqlDialectKind.TSql);

        Assert.Equal(2, failures.Count);
        Assert.All(failures, failure => Assert.Contains("but the query succeeded", failure, StringComparison.Ordinal));
    }

    [Fact]
    public void Run_ExpectedRows_AreComparedOnBothLayouts()
    {
        string probeDir = this.WriteCorpus("03-query-syntax.json", """
            [
              { "name": "wrong_rows", "setup": ["CREATE TABLE [t] ([id] INTEGER)", "INSERT INTO [t] ([id]) VALUES (1)"],
                "query": "SELECT [id] FROM [t]", "expected": ["999"] }
            ]
            """);
        using var host = new DialectProfileTestHost("SCDB_ProbeRunnerD", "prd");

        var failures = DialectProbeTestRunner.Run(host.Factory, host.Root, probeDir, SqlDialectKind.TSql);

        Assert.Equal(2, failures.Count);
        Assert.All(failures, failure => Assert.Contains("expected [999], actual [1]", failure, StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("[TSql, directory]", StringComparison.Ordinal));
        Assert.Contains(failures, failure => failure.Contains("[TSql, single-file]", StringComparison.Ordinal));
    }

    [Fact]
    public void Run_ACaseDeclaringBothRowsAndAnError_IsRejected()
    {
        string probeDir = this.WriteCorpus("05-errors.json", """
            [
              { "name": "both", "setup": [], "query": "SELECT 1", "expected": ["1"], "error": "boom" }
            ]
            """);
        using var host = new DialectProfileTestHost("SCDB_ProbeRunnerE", "pre");

        var failures = DialectProbeTestRunner.Run(host.Factory, host.Root, probeDir, SqlDialectKind.TSql);

        var failure = Assert.Single(failures);
        Assert.Contains("never both", failure, StringComparison.Ordinal);
    }

    private string WriteCorpus(string fileName, string json)
    {
        string probeDir = Path.Combine(this._root, "probes");
        Directory.CreateDirectory(probeDir);
        File.WriteAllText(Path.Combine(probeDir, fileName), json);
        return probeDir;
    }
}
