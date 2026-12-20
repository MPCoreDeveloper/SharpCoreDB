// <copyright file="CryptoAgilityKdfHashTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Security.Cryptography;
using SharpCoreDB.Services;
using SharpCoreDB.Services.Cryptography;
using Xunit;

/// <summary>Issue #767, phase P1: KDF, key-wrap, hash and signature suites match their references.</summary>
public sealed class CryptoAgilityKdfHashTests
{
    [Fact]
    public void KdfAndWrapSuites_MatchReferenceImplementations()
    {
        var ikm = "password"u8.ToArray();
        var salt = "salt"u8.ToArray();
        var parameters = new KdfParameters(1000);
        Assert.Equal(
            Rfc2898DeriveBytes.Pbkdf2(ikm, salt, 1000, HashAlgorithmName.SHA256, 32),
            CryptoSuiteRegistry.RequireKdf(KdfSuiteId.Pbkdf2Sha256V1).DeriveKey(ikm, salt, parameters, 32));
        Assert.Equal(
            Rfc2898DeriveBytes.Pbkdf2(ikm, salt, 1000, HashAlgorithmName.SHA512, 32),
            CryptoSuiteRegistry.RequireKdf(KdfSuiteId.Pbkdf2Sha512V1).DeriveKey(ikm, salt, parameters, 32));

        var hkdfSuite = CryptoSuiteRegistry.RequireKdf(KdfSuiteId.HkdfSha256V1);
        var expanded = hkdfSuite.DeriveKey(ikm, salt, new KdfParameters(Info: "scdb-hybrid-wrap-v1"), 32);
        var reference = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, reference, salt, "scdb-hybrid-wrap-v1"u8);
        Assert.Equal(reference, expanded);
        Assert.NotEqual(expanded, hkdfSuite.DeriveKey(ikm, salt, new KdfParameters(Info: "other"), 32));

        var kek = RandomNumberGenerator.GetBytes(32);
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrapped = AesGcmEncryption.WrapKey(kek, dek);
        Assert.Equal(60, wrapped.Length);
        Assert.Equal(dek, AesGcmEncryption.UnwrapKey(kek, wrapped));
        Assert.Equal(dek, CryptoSuiteRegistry.RequireKeyWrap(KeyWrapSuiteId.Aes256GcmWrapV1).Unwrap(kek, wrapped));
        wrapped[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => AesGcmEncryption.UnwrapKey(kek, wrapped));
        Assert.Throws<ArgumentException>(() => AesGcmEncryption.UnwrapKey(kek, new byte[16]));
    }

    [Fact]
    public void HashAndSignatureSuites_Work()
    {
        var data = "manifest-payload"u8.ToArray();
        Assert.Equal(SHA256.HashData(data), CryptoSuiteRegistry.RequireHash(HashSuiteId.Sha256V1).ComputeHash(data));
        Assert.Equal(SHA512.HashData(data), CryptoSuiteRegistry.RequireHash(HashSuiteId.Sha512V1).ComputeHash(data));
        Span<byte> destination = stackalloc byte[64];
        Assert.Equal(32, Sha256HashSuite.Instance.ComputeHash(data, destination));
        Assert.Throws<ArgumentException>(() => Sha256HashSuite.Instance.ComputeHash(data, new byte[16]));

        var signatureSuite = EcdsaP256Sha256V1Suite.Instance;
        if (!signatureSuite.IsSupported)
        {
            return;
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = ecdsa.ExportPkcs8PrivateKey();
        var publicKey = ecdsa.ExportSubjectPublicKeyInfo();
        var signature = signatureSuite.Sign(privateKey, data);
        Assert.True(signatureSuite.Verify(publicKey, data, signature));
        Assert.False(signatureSuite.Verify(publicKey, "tampered"u8, signature));
        signature[0] ^= 0x01;
        Assert.False(signatureSuite.Verify(publicKey, data, signature));
    }
}
