// <copyright file="PlatformOptimizationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using SharpCoreDB.Platform;
using Xunit;

/// <summary>
/// Pins the capability surface the SIMD dispatch chains read (issue #630, the <c>Platform/**</c> part of the
/// <c>engine-core</c> mutation slice). The invariants matter more than the values: a host that reports AVX2 must also
/// report SIMD, NEON only exists on ARM, and every accessor returns something a caller can use.
/// </summary>
public sealed class PlatformOptimizationTests
{
    [Fact]
    public void PlatformArchitecture_IsReported()
    {
        Assert.False(string.IsNullOrWhiteSpace(PlatformOptimizations.PlatformArchitecture));
    }

    [Fact]
    public void OptimizationLevel_IsReported()
    {
        Assert.False(string.IsNullOrWhiteSpace(PlatformOptimizations.OptimizationLevel));
    }

    [Fact]
    public void SimdRegisterWidth_IsAPositiveByteCount()
    {
        Assert.True(PlatformOptimizations.SimdRegisterWidthBytes > 0);
    }

    [Fact]
    public void Avx2_ImpliesSimd()
    {
        if (PlatformOptimizations.IsAVX2Enabled)
        {
            Assert.True(PlatformOptimizations.IsSIMDEnabled);
        }
    }

    [Fact]
    public void Neon_OnlyExistsOnArm()
    {
        if (PlatformOptimizations.IsNEONEnabled)
        {
            Assert.Contains("arm", PlatformOptimizations.PlatformArchitecture, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void GetPlatformInfo_MentionsTheArchitecture()
    {
        var info = PlatformOptimizations.GetPlatformInfo();

        Assert.False(string.IsNullOrWhiteSpace(info));
        Assert.Contains(PlatformOptimizations.PlatformArchitecture, info, StringComparison.OrdinalIgnoreCase);
    }
}
