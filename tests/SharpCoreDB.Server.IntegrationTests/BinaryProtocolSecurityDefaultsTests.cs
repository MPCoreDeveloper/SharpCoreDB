// <copyright file="BinaryProtocolSecurityDefaultsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Pins the secure-by-default posture of the optional PostgreSQL-wire endpoint (GHSA-7fhm-ff59-2gx2).
/// </summary>
public sealed class BinaryProtocolSecurityDefaultsTests
{
    [Fact]
    public void ServerConfiguration_EnableBinaryProtocol_IsDisabledByDefault()
    {
        var configuration = new ServerConfiguration
        {
            ServerName = "DefaultsTest",
            BindAddress = "127.0.0.1",
            GrpcPort = 5001,
            DefaultDatabase = "testdb",
            Databases = [],
            Security = new SecurityConfiguration
            {
                TlsCertificatePath = "server.pfx",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
            },
        };

        Assert.False(configuration.EnableBinaryProtocol);
    }
}
