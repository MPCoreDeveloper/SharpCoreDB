// <copyright file="ScdbFileDeprecationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Reflection;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Pins the deprecation contract of the legacy <see cref="ScdbFile"/> prototype (ROADMAP.md › In Progress):
/// the type stays in the shipped assembly for binary compatibility, and an <see cref="ObsoleteAttribute"/>
/// must point a caller at <c>SingleFileStorageProvider</c> so nobody starts against the unfinished API.
/// </summary>
public sealed class ScdbFileDeprecationTests
{
    [Fact]
    public void ScdbFile_IsMarkedObsolete_AndNamesTheSupportedProvider()
    {
        var attribute = typeof(ScdbFile).GetCustomAttribute<ObsoleteAttribute>();

        Assert.NotNull(attribute);
        Assert.False(attribute!.IsError);
        Assert.Contains("SingleFileStorageProvider", attribute.Message, StringComparison.Ordinal);
    }
}
