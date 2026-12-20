// <copyright file="CryptoAgilityV3BootstrapTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Security.Cryptography;
using SharpCoreDB.Services.Cryptography;
using Xunit;

/// <summary>Issue #767, phase P2: the CryptoBootstrap record and its wrap AAD.</summary>
public sealed class CryptoAgilityV3BootstrapTests
{
    private static CryptoBootstrap CreateBootstrap() => new()
    {
        FormatVersion = 3,
        FileId = RandomNumberGenerator.GetBytes(CryptoBootstrap.FileIdSize),
        AeadSuite = AeadSuiteId.Aes256GcmV1,
        KdfSuite = KdfSuiteId.Pbkdf2Sha256V1,
        KeyId = 1,
        KeyMaterialKind = CryptoBootstrap.KeyMaterialWrapped,
    };

    [Fact]
    public void Bootstrap_RoundTrips_AndTamperFailsItsChecksum()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var core = CreateBootstrap();
        var wrap = CryptoEnvelope.CreatePasswordWrap(core, "pw", KdfSuiteId.Pbkdf2Sha256V1, 1000, dek, "password");
        var bootstrap = core with { Wraps = [wrap] };

        var bytes = bootstrap.Serialize();
        Assert.Equal(CryptoBootstrap.Magic.ToArray(), bytes[..CryptoBootstrap.MagicSize]);
        var parsed = CryptoBootstrap.Parse(bytes);
        Assert.Equal(bootstrap.FileId, parsed.FileId);
        Assert.Equal(AeadSuiteId.Aes256GcmV1, parsed.AeadSuite);
        Assert.Equal(KdfSuiteId.Pbkdf2Sha256V1, parsed.KdfSuite);
        Assert.Equal(bootstrap.KeyId, parsed.KeyId);
        var parsedWrap = Assert.Single(parsed.Wraps);
        Assert.Equal(wrap.Recipient, parsedWrap.Recipient);
        Assert.Equal(dek, CryptoEnvelope.UnwrapPasswordWrap(parsed, parsedWrap, "pw"));

        bytes[^1] ^= 0x01;
        Assert.False(CryptoBootstrap.TryParse(bytes, out _));
        Assert.Throws<InvalidDataException>(() => CryptoBootstrap.Parse(bytes));
    }

    [Fact]
    public void TamperedSuiteMetadata_FailsUnwrap_AndAddingAWrapKeepsTheOldOneValid()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var core = CreateBootstrap();
        var first = CryptoEnvelope.CreatePasswordWrap(core, "pw", KdfSuiteId.Pbkdf2Sha256V1, 1000, dek, "first");
        var bootstrap = core with { Wraps = [first] };
        var parsed = CryptoBootstrap.Parse(bootstrap.Serialize());

        // Flipping the active suite id in the core changes the wrap AAD: unwrap fails closed.
        var tampered = parsed with { AeadSuite = AeadSuiteId.ChaCha20Poly1305V1 };
        Assert.ThrowsAny<CryptographicException>(() =>
            CryptoEnvelope.UnwrapPasswordWrap(tampered, tampered.Wraps[0], "pw"));

        // Adding a second recipient does not invalidate the existing wrap.
        var second = CryptoEnvelope.CreatePasswordWrap(parsed, "pw", KdfSuiteId.Pbkdf2Sha512V1, 1000, dek, "second");
        var both = parsed with { Wraps = [parsed.Wraps[0], second] };
        var reparsed = CryptoBootstrap.Parse(both.Serialize());
        Assert.Equal(2, reparsed.Wraps.Count);
        Assert.Equal(dek, CryptoEnvelope.UnwrapPasswordWrap(reparsed, reparsed.Wraps[0], "pw"));
        Assert.Equal(dek, CryptoEnvelope.UnwrapPasswordWrap(reparsed, reparsed.Wraps[1], "pw"));
    }
}
