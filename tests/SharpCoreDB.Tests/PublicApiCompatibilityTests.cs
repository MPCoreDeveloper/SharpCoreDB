// <copyright file="PublicApiCompatibilityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Guards public API shapes that ApiCompat checks against the published baseline when the package is packed: a member
/// added in the middle of a public enum shifts the later values, and widening a record's primary constructor removes
/// the shipped constructor and <c>Deconstruct</c> from the metadata.
/// </summary>
public sealed class PublicApiCompatibilityTests
{
    [Fact]
    public void SetOperationType_ShippedMembers_KeepTheirNumericValues()
    {
        Assert.Equal(0, (int)SetOperationType.Union);
        Assert.Equal(1, (int)SetOperationType.UnionAll);
        Assert.Equal(2, (int)SetOperationType.Intersect);
        Assert.Equal(3, (int)SetOperationType.Except);
    }

    [Fact]
    public void ViewDefinition_ShippedConstructorAndDeconstruct_StillExist()
    {
        var view = new ViewDefinition("v", "SELECT 1", false);
        var (name, selectQuery, isMaterialized) = view;

        Assert.Equal("v", name);
        Assert.Equal("SELECT 1", selectQuery);
        Assert.False(isMaterialized);
        Assert.Null(view.Columns);
        Assert.False(view.WithCheckOption);

        var withColumns = new ViewDefinition("v2", "SELECT 1", false, ["x"], true);
        Assert.Equal(["x"], withColumns.Columns);
        Assert.True(withColumns.WithCheckOption);
    }
}
