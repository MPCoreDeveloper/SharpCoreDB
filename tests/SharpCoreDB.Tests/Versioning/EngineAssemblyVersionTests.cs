// <copyright file="EngineAssemblyVersionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Reflection;
using SharpCoreDB;

namespace SharpCoreDB.Tests.Versioning;

/// <summary>
/// The engine assembly must carry the version its project declares. It shipped with
/// <c>GenerateAssemblyInfo=false</c> and a <c>Properties/AssemblyInfo.cs</c> that held only
/// <c>InternalsVisibleTo</c>, so the <c>AssemblyVersion</c>/<c>FileVersion</c>/<c>InformationalVersion</c>
/// properties in <c>SharpCoreDB.csproj</c> were never emitted: the assembly reported <c>0.0.0.0</c> and a
/// consumer (SCDMS) displayed a placeholder engine version. These facts fail on that pre-fix build and pass
/// once the assembly info is generated.
/// </summary>
public sealed class EngineAssemblyVersionTests
{
    private static readonly Assembly Engine = typeof(DatabaseFactory).Assembly;

    [Fact]
    public void AssemblyVersion_IsNotTheAllZeroDefault()
    {
        // 0.0.0.0 is what the runtime reports for an assembly with no AssemblyVersionAttribute.
        Version? version = Engine.GetName().Version;

        Assert.NotNull(version);
        Assert.NotEqual(new Version(0, 0, 0, 0), version);
    }

    [Fact]
    public void FileVersion_IsPresentAndNotAPlaceholder()
    {
        string? fileVersion = Engine.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;

        Assert.False(string.IsNullOrWhiteSpace(fileVersion));
        Assert.False(fileVersion!.StartsWith("0.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public void InformationalVersion_IsPresentAndNotAPlaceholder()
    {
        string? informational = Engine.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.False(string.IsNullOrWhiteSpace(informational));
        Assert.False(informational!.StartsWith("0.0.0", StringComparison.Ordinal));
    }
}