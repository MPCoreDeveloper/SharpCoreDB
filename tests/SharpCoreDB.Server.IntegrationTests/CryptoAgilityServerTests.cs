// <copyright file="CryptoAgilityServerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Security;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Issue #767, phase P5: PHC-style user hashes, JWT key rotation with <c>kid</c> and TLS policy.</summary>
public sealed class CryptoAgilityServerTests
{
    [Fact]
    public void ConfiguredUserPasswordHasher_UsesPhcHash_AndAcceptsLegacySha256()
    {
        var hash = ConfiguredUserPasswordHasher.Hash("Correct-Horse-123!");
        Assert.StartsWith("pbkdf2-sha256$600000$", hash, StringComparison.Ordinal);
        Assert.True(ConfiguredUserPasswordHasher.Verify("Correct-Horse-123!", hash));
        Assert.False(ConfiguredUserPasswordHasher.Verify("Wrong-Password-123!", hash));
        Assert.False(ConfiguredUserPasswordHasher.Verify("Correct-Horse-123!", "pbkdf2-sha256$notanumber$c2FsdA==$aGFzaA=="));
        Assert.False(ConfiguredUserPasswordHasher.Verify("Correct-Horse-123!", "pbkdf2-sha256$1000$%%%$%%%"));

        var legacy = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("Legacy-Password-123!")));
        Assert.True(ConfiguredUserPasswordHasher.Verify("Legacy-Password-123!", legacy));
        Assert.True(ConfiguredUserPasswordHasher.Verify("Legacy-Password-123!", legacy.ToUpperInvariant()));
        Assert.False(ConfiguredUserPasswordHasher.Verify("Other-Password-123!", legacy));
        Assert.False(ConfiguredUserPasswordHasher.Verify("Legacy-Password-123!", null));
    }

    [Fact]
    public void JwtKeyRing_RotatesWithKid_AndRejectsUnknownKeys()
    {
        var ring = new Dictionary<string, string>
        {
            ["k1"] = "first-signing-secret-32-characters!!",
            ["k2"] = "second-signing-secret-32-characters!",
        };
        var issuer = new JwtTokenService(ring, "k2");
        var token = issuer.GenerateToken("alice", "session-1", "admin");
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Equal("k2", jwt.Header.Kid);

        var validator = new JwtTokenService(ring, "k1");
        var principal = validator.ValidateToken(token);
        Assert.Equal("alice", principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("session-1", validator.GetSessionIdFromToken(principal));

        var otherRing = new JwtTokenService(
            new Dictionary<string, string> { ["k1"] = "another-signing-secret-32-characters" }, "k1");
        Assert.Throws<SecurityTokenValidationException>(() => otherRing.ValidateToken(token));

        var single = new JwtTokenService("legacy-signing-secret-32-characters!!");
        var legacyToken = single.GenerateToken("bob", "session-2");
        Assert.Equal("default", new JwtSecurityTokenHandler().ReadJwtToken(legacyToken).Header.Kid);
        Assert.Equal("bob", single.ValidateToken(legacyToken).FindFirst(ClaimTypes.NameIdentifier)?.Value);
    }

    [Fact]
    public void ServerConfiguration_DefaultsToTls13()
    {
        var security = new SecurityConfiguration
        {
            TlsCertificatePath = "cert.pfx",
            JwtSecretKey = "test-signing-secret-32-characters!",
        };
        Assert.Equal("Tls13", security.MinimumTlsVersion);
    }
}
