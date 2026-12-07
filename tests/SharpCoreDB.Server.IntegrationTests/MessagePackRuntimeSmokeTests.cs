// <copyright file="MessagePackRuntimeSmokeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using MessagePack;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Runtime smoke for the MessagePack 4.0.0 override used by the Aspire/StreamJsonRpc/KubernetesClient stack
/// (issue #615). The AppHost/Aspire projects are not exercised at runtime by the unit suites, so this proves the
/// resolved assembly is really 4.x (not a 3.x transitive) and that it loads and round-trips at runtime — not just
/// that it compiles.
/// </summary>
public sealed class MessagePackRuntimeSmokeTests
{
    [Fact]
    public void ResolvedAssembly_IsMajorVersionFour()
    {
        var version = typeof(MessagePackSerializer).Assembly.GetName().Version;

        Assert.NotNull(version);
        Assert.Equal(4, version!.Major);
    }

    [Fact]
    public void RoundTrip_SerializeDeserialize_Succeeds()
    {
        var value = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["alpha"] = 1,
            ["beta"] = 2,
        };

        var bytes = MessagePackSerializer.Serialize(value);

        Assert.NotEmpty(bytes);

        var roundTripped = MessagePackSerializer.Deserialize<Dictionary<string, int>>(bytes);

        Assert.Equal(2, roundTripped.Count);
        Assert.Equal(1, roundTripped["alpha"]);
        Assert.Equal(2, roundTripped["beta"]);
    }
}
