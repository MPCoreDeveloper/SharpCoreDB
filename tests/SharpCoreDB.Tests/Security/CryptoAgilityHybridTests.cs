// <copyright file="CryptoAgilityHybridTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Security.Cryptography;
using SharpCoreDB.Services.Cryptography;
using Xunit;

/// <summary>Issue #767, phase P4: hybrid ML-KEM-768 + ECDH wrap and composite ML-DSA signatures.</summary>
public sealed class CryptoAgilityHybridTests
{
    [Fact]
    public void HybridWrap_RoundTrips_AndFailsClosedOnTamperOrWrongRecipient()
    {
        var suite = CryptoSuiteRegistry.RequireKeyWrapIfSupported(KeyWrapSuiteId.HybridMlKem768EcdhP256WrapV1);
        if (suite is null)
        {
            return;
        }

        HybridMlKem768EcdhP256WrapV1Suite.GenerateRecipientKeyPair(out var publicKey, out var privateKey);
        HybridMlKem768EcdhP256WrapV1Suite.GenerateRecipientKeyPair(out _, out var otherPrivateKey);
        var dek = RandomNumberGenerator.GetBytes(32);
        var aad = "bootstrap-core"u8.ToArray();

        var wrapped = suite.Wrap(publicKey, dek, aad);
        Assert.Equal(dek, suite.Unwrap(privateKey, wrapped, aad));
        Assert.ThrowsAny<CryptographicException>(() => suite.Unwrap(otherPrivateKey, wrapped, aad));
        Assert.ThrowsAny<CryptographicException>(() => suite.Unwrap(privateKey, wrapped, "other-aad"u8));

        wrapped[4] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => suite.Unwrap(privateKey, wrapped, aad));
        Assert.ThrowsAny<CryptographicException>(() => suite.Unwrap(privateKey, [1, 2, 3, 4, 5], aad));
    }

    [Fact]
    public void HybridWrap_InBootstrap_AuthenticatesRecipientMetadata()
    {
        var suite = CryptoSuiteRegistry.RequireKeyWrapIfSupported(KeyWrapSuiteId.HybridMlKem768EcdhP256WrapV1);
        if (suite is null)
        {
            return;
        }

        HybridMlKem768EcdhP256WrapV1Suite.GenerateRecipientKeyPair(out var publicKey, out var privateKey);
        var dek = RandomNumberGenerator.GetBytes(32);
        var core = new CryptoBootstrap
        {
            FileId = RandomNumberGenerator.GetBytes(CryptoBootstrap.FileIdSize),
            AeadSuite = AeadSuiteId.Aes256GcmV1,
            KdfSuite = KdfSuiteId.Pbkdf2Sha256V1,
            KeyId = 1,
            KeyMaterialKind = CryptoBootstrap.KeyMaterialWrapped,
        };
        var placeholder = new CryptoWrapEntry
        {
            WrapSuite = KeyWrapSuiteId.HybridMlKem768EcdhP256WrapV1,
            Recipient = "recipient-1",
        };
        var aad = core.BuildWrapAssociatedData(placeholder);
        var wrap = placeholder with { WrappedKey = suite.Wrap(publicKey, dek, aad) };
        var parsed = CryptoBootstrap.Parse((core with { Wraps = [wrap] }).Serialize());
        var parsedWrap = Assert.Single(parsed.Wraps);

        Assert.Equal(
            dek,
            suite.Unwrap(privateKey, parsedWrap.WrappedKey, parsed.BuildWrapAssociatedData(parsedWrap)));
        var tampered = parsedWrap with { Recipient = "recipient-2" };
        Assert.ThrowsAny<CryptographicException>(
            () => suite.Unwrap(privateKey, tampered.WrappedKey, parsed.BuildWrapAssociatedData(tampered)));
    }

    [Fact]
    public void CompositeSignature_RoundTrips_AndFailsClosedOnTamper()
    {
        var suite = CryptoSuiteRegistry.RequireSignatureIfSupported(SignatureSuiteId.CompositeMlDsa65EcdsaP256V1);
        if (suite is null)
        {
            return;
        }

        CompositeMlDsa65EcdsaP256V1Suite.GenerateKeyPair(out var publicKey, out var privateKey);
        CompositeMlDsa65EcdsaP256V1Suite.GenerateKeyPair(out var otherPublicKey, out _);
        var data = "backup-manifest-payload"u8.ToArray();
        var signature = suite.Sign(privateKey, data);

        Assert.True(suite.Verify(publicKey, data, signature));
        Assert.False(suite.Verify(otherPublicKey, data, signature));
        Assert.False(suite.Verify(publicKey, "tampered"u8, signature));
        signature[0] ^= 0x01;
        Assert.False(suite.Verify(publicKey, data, signature));
    }
}
