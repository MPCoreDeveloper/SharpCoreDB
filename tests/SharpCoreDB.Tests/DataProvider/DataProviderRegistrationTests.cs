// <copyright file="DataProviderRegistrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests.DataProvider;

using System.Data.Common;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Regression tests for issue #1218: DbProviderFactories must resolve the documented SharpCoreDB invariant name.
/// </summary>
public sealed class DataProviderRegistrationTests
{
    [Fact]
    public void DbProviderFactories_GetFactory_WithSharpCoreDB_ReturnsProviderFactory()
    {
        var factory = DbProviderFactories.GetFactory("SharpCoreDB");

        Assert.IsType<SharpCoreDBProviderFactory>(factory);
        using var connection = factory.CreateConnection();
        Assert.IsType<SharpCoreDBConnection>(connection);
    }
}
