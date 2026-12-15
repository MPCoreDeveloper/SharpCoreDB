// <copyright file="ProviderVersionAndWarningSinkTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Issue #676 items 2 and 6: the provider advertised the literal <c>SharpCoreDB 1.0.0</c> on every release, and
/// lenient validation wrote "SQL Security Validation Warnings" to the host's console for any statement with a
/// literal in it.
/// </summary>
public sealed class ProviderVersionAndWarningSinkTests
{
    [Fact]
    public void ServerVersion_OnA2_3_12Provider_ReportsTheAssemblyVersion()
    {
        using var connection = new SharpCoreDBConnection("Path=:memory:");

        var assemblyVersion = typeof(SharpCoreDBConnection).Assembly.GetName().Version;
        Assert.NotNull(assemblyVersion);

        Assert.Equal($"SharpCoreDB {assemblyVersion!.ToString(3)}", connection.ServerVersion);
        Assert.DoesNotContain("1.0.0", connection.ServerVersion, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateQuery_LenientWarning_IsDeliveredToTheSink()
    {
        var received = new List<string>();
        var previous = SqlQueryValidator.WarningSink;
        SqlQueryValidator.WarningSink = message => received.Add(message);

        try
        {
            SqlQueryValidator.ValidateQuery(
                "SELECT * FROM t WHERE name = 'literal'",
                new Dictionary<string, object?>(),
                SqlQueryValidator.ValidationMode.Lenient);
        }
        finally
        {
            SqlQueryValidator.WarningSink = previous;
        }

        Assert.Single(received);
        Assert.Contains("SQL Security Validation Warnings", received[0], StringComparison.Ordinal);
        Assert.Contains("SELECT * FROM t WHERE name = 'literal'", received[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateQuery_NoSink_StaysSilentAndDoesNotThrow()
    {
        var previous = SqlQueryValidator.WarningSink;
        SqlQueryValidator.WarningSink = null;

        try
        {
            SqlQueryValidator.ValidateQuery(
                "SELECT * FROM t WHERE name = 'literal'",
                new Dictionary<string, object?>(),
                SqlQueryValidator.ValidationMode.Lenient);
        }
        finally
        {
            SqlQueryValidator.WarningSink = previous;
        }

        Assert.Null(SqlQueryValidator.WarningSink);
    }
}
