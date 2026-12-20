// <copyright file="CryptoAgilityAeadAdapterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Security.Cryptography;
using System.Text;
using SharpCoreDB.Services;
using SharpCoreDB.Services.Cryptography;
using Xunit;

/// <summary>Issue #767, phase P1: AEAD adapters keep the legacy wire layout through the suite registry.</summary>
public sealed class CryptoAgilityAeadAdapterTests
{
    [Fact]
    public void AesGcmFrame_KeepsLegacyLayout_AndCrossDecryptsWithCryptoService()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes("classified-payload-through-the-suite-registry");
        var aad = Encoding.UTF8.GetBytes("page-context");

        using var aes = new AesGcmEncryption(key);
        var aadFrame = aes.Encrypt(plaintext, aad);
        Assert.Equal(plaintext.Length + AesGcmEncryption.OverheadSize, aadFrame.Length);
        Assert.Equal(Aes256GcmV1Suite.OverheadBytes, AesGcmEncryption.OverheadSize);
        Assert.Equal(plaintext, aes.Decrypt(aadFrame, aad));
        Assert.ThrowsAny<CryptographicException>(() => aes.Decrypt(aadFrame, "other-aad"u8));

        using var service = new CryptoService();
        var frame = aes.Encrypt(plaintext);
        var serviceFrame = service.Encrypt(key, plaintext);
        Assert.Equal(plaintext.Length + Aes256GcmV1Suite.OverheadBytes, serviceFrame.Length);
        Assert.Equal(plaintext, aes.Decrypt(serviceFrame));
        Assert.Equal(plaintext, service.Decrypt(key, frame));

        var destination = new byte[plaintext.Length];
        Assert.True(service.TryDecrypt(key, serviceFrame, destination));
        Assert.Equal(plaintext, destination);
        serviceFrame[^1] ^= 0x5A;
        Assert.False(service.TryDecrypt(key, serviceFrame, destination));
    }

    [Fact]
    public void ChaChaSuite_RoundTrips_AndFailsClosedOnTamper()
    {
        var suite = ChaCha20Poly1305V1Suite.Instance;
        if (!suite.IsSupported)
        {
            return;
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(ChaCha20Poly1305V1Suite.NonceBytes);
        var plaintext = RandomNumberGenerator.GetBytes(300);
        var aad = "temporal-context"u8.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[ChaCha20Poly1305V1Suite.TagBytes];
        using var cipher = CryptoSuiteRegistry.RequireAead(AeadSuiteId.ChaCha20Poly1305V1).CreateCipher(key);
        cipher.Encrypt(nonce, plaintext, ciphertext, tag, aad);

        var decrypted = new byte[plaintext.Length];
        cipher.Decrypt(nonce, ciphertext, tag, decrypted, aad);
        Assert.Equal(plaintext, decrypted);
        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(nonce, ciphertext, tag, decrypted, "other"u8));

        ciphertext[10] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(nonce, ciphertext, tag, decrypted, aad));
    }
}
