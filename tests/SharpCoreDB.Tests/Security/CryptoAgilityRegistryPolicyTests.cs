// <copyright file="CryptoAgilityRegistryPolicyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using SharpCoreDB.Services.Cryptography;
using Xunit;

/// <summary>Issue #767, phase P1: closed suite registry and fail-closed crypto policy.</summary>
public sealed class CryptoAgilityRegistryPolicyTests
{
    [Fact]
    public void Registry_IsClosed_AndUnknownIdsFailClosed()
    {
        Assert.True(CryptoSuiteRegistry.TryGetAead(AeadSuiteId.Aes256GcmV1, out var aes));
        Assert.Same(Aes256GcmV1Suite.Instance, aes);
        Assert.True(CryptoSuiteRegistry.IsKnownAead(AeadSuiteId.ChaCha20Poly1305V1));
        Assert.Equal(
            [AeadSuiteId.Aes256GcmV1, AeadSuiteId.ChaCha20Poly1305V1],
            [.. CryptoSuiteRegistry.RegisteredAeadSuites.OrderBy(static id => id)]);
        Assert.Equal(
            [KdfSuiteId.Pbkdf2Sha256V1, KdfSuiteId.Pbkdf2Sha512V1, KdfSuiteId.HkdfSha256V1],
            [.. CryptoSuiteRegistry.RegisteredKdfSuites.OrderBy(static id => id)]);

        var aead = Assert.Throws<UnknownCryptoSuiteException>(() => CryptoSuiteRegistry.RequireAead((AeadSuiteId)99));
        Assert.Equal("AEAD", aead.SuiteKind);
        Assert.Equal(99, aead.SuiteId);
        Assert.Throws<UnknownCryptoSuiteException>(() => CryptoSuiteRegistry.RequireKdf((KdfSuiteId)99));
        Assert.Throws<UnknownCryptoSuiteException>(() => CryptoSuiteRegistry.RequireKeyWrap((KeyWrapSuiteId)99));
        Assert.Throws<UnknownCryptoSuiteException>(() => CryptoSuiteRegistry.RequireSignature((SignatureSuiteId)99));
        Assert.Throws<UnknownCryptoSuiteException>(() => CryptoSuiteRegistry.RequireHash((HashSuiteId)99));
    }

    [Fact]
    public void Policy_DefaultsToLegacyWrite_AndRevokedSuitesFailClosed()
    {
        var policy = CryptoPolicy.Default;
        Assert.Equal(AeadSuiteId.Aes256GcmV1, policy.WriteSuite);
        Assert.Equal(KdfSuiteId.Pbkdf2Sha256V1, policy.WriteKdfSuite);
        Assert.Contains(AeadSuiteId.Aes256GcmV1, policy.AllowedReadSuites);
        Assert.Contains(AeadSuiteId.ChaCha20Poly1305V1, policy.AllowedReadSuites);
        policy.ValidateRead(AeadSuiteId.Aes256GcmV1, "legacy.scdb");
        policy.ValidateWrite(AeadSuiteId.Aes256GcmV1, "legacy.scdb");

        var revoked = policy.WithRevoked(AeadSuiteId.Aes256GcmV1);
        var ex = Assert.Throws<RevokedCryptoSuiteException>(
            () => revoked.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb"));
        Assert.Equal(AeadSuiteId.Aes256GcmV1, ex.Suite);
        Assert.Equal("/data/old.scdb", ex.Path);
        Assert.Contains("UpgradeCryptoSuiteAsync", ex.Message);
        Assert.Throws<RevokedCryptoSuiteException>(
            () => revoked.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb", migration: true));

        var admin = revoked.WithRevokedForMigration();
        admin.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb", migration: true);
        Assert.Throws<RevokedCryptoSuiteException>(
            () => admin.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb"));
        Assert.Throws<RevokedCryptoSuiteException>(
            () => admin.ValidateWrite(AeadSuiteId.Aes256GcmV1, "/data/old.scdb"));

        var bOnly = CryptoPolicy.For(AeadSuiteId.ChaCha20Poly1305V1);
        Assert.Throws<UnsupportedCryptoSuiteException>(
            () => bOnly.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb"));
        Assert.Throws<UnsupportedCryptoSuiteException>(
            () => bOnly.ValidateWrite(AeadSuiteId.Aes256GcmV1, "/data/old.scdb"));
        bOnly.ValidateWrite(AeadSuiteId.ChaCha20Poly1305V1, "/data/new.scdb");

        var ab = CryptoPolicy.ForRead(AeadSuiteId.Aes256GcmV1, AeadSuiteId.ChaCha20Poly1305V1)
            .WithWrite(AeadSuiteId.ChaCha20Poly1305V1);
        Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, ab.WriteSuite);
        ab.ValidateRead(AeadSuiteId.Aes256GcmV1, "/data/old.scdb");
        ab.ValidateWrite(AeadSuiteId.ChaCha20Poly1305V1, "/data/new.scdb");
    }
}
