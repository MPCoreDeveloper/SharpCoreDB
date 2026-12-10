// <copyright file="QueryPlanJsonTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// <see cref="QueryPlan.ToJson"/> keeps the documented contract shape and goes through the source-generated JSON metadata.
/// <para>
/// The plan is the shared contract between the embedded engine and the gRPC server, and it is meant to be produced in a
/// native-AOT deployment — where the reflection <c>JsonSerializer.Serialize(object)</c> overload raises IL2026/IL3050 and is
/// not available at all. Making the serialization AOT-safe only counts if the JSON is unchanged, so this pins the shape.
/// </para>
/// </summary>
public sealed class QueryPlanJsonTests
{
    [Fact]
    public void ToJson_KeepsThePascalCaseContractShape()
    {
        var plan = QueryPlanExplainer.Explain("SELECT id, body FROM notes WHERE id > 1 ORDER BY body LIMIT 5");

        var json = plan.ToJson();

        // Property order = declaration order, deliberately: a consumer may compare the documents byte for byte.
        Assert.StartsWith("{\"Version\":1,\"Statement\":\"SELECT", json, StringComparison.Ordinal);
        Assert.Contains("\"Operator\":\"Project\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Operator\":\"Limit\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Target\":\"notes\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJson_RoundTripsThroughTheSourceGeneratedMetadata()
    {
        var plan = QueryPlanExplainer.Explain("SELECT id FROM notes");

        // Same path the AOT build uses: the context's JsonTypeInfo, no reflection.
        var restored = AotJsonSerializer.Deserialize<QueryPlan>(plan.ToJson());

        Assert.NotNull(restored);
        Assert.Equal(plan.Version, restored!.Version);
        Assert.Equal(plan.Statement, restored.Statement);
        Assert.Equal("Project", restored.Root.Operator);
        Assert.Equal("notes", Assert.Single(restored.Root.Children).Target);
    }
}
