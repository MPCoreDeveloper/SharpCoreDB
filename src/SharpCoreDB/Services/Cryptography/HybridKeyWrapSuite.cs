// <copyright file="HybridKeyWrapSuite.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

/// <summary>
/// Hybrid ML-KEM-768 + ECDH P-256 key wrap (identifier 2, issue #767): both shared secrets are combined through
/// HKDF-SHA256 and the derived KEK wraps the DEK with AES-256-GCM. The key-encryption-key argument is the
/// recipient key envelope (public key bytes for <see cref="Wrap"/>, private key bytes for <see cref="Unwrap"/>).
/// </summary>
public sealed class HybridMlKem768EcdhP256WrapV1Suite : IKeyWrapSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static HybridMlKem768EcdhP256WrapV1Suite Instance { get; } = new();

    private HybridMlKem768EcdhP256WrapV1Suite()
    {
    }

    /// <inheritdoc />
    public KeyWrapSuiteId Id => KeyWrapSuiteId.HybridMlKem768EcdhP256WrapV1;

    /// <inheritdoc />
    public bool IsSupported => MLKem.IsSupported && HybridKeyEnvelope.EcdhSupported;

    /// <summary>Generates a recipient key pair (ML-KEM-768 + ECDH P-256) in the suite's envelope format.</summary>
    /// <param name="publicKey">The recipient public key envelope.</param>
    /// <param name="privateKey">The recipient private key envelope.</param>
    public static void GenerateRecipientKeyPair(out byte[] publicKey, out byte[] privateKey)
    {
        Instance.EnsureSupported();
        HybridKeyEnvelope.GenerateRecipientKeyPair(out publicKey, out privateKey);
    }

    /// <inheritdoc />
    public byte[] Wrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> dataEncryptionKey,
        ReadOnlySpan<byte> associatedData = default)
    {
        EnsureSupported();
        if (!HybridKeyEnvelope.TryUnpack2(keyEncryptionKey, out var kemPublic, out var ecdhPublic))
        {
            throw new CryptographicException("The hybrid recipient public key envelope is malformed.");
        }

        using var kem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, kemPublic);
        kem.Encapsulate(out var kemCiphertext, out var mlKemSecret);
        try
        {
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var recipient = ECDiffieHellman.Create();
            recipient.ImportSubjectPublicKeyInfo(ecdhPublic, out _);
            var ecdhSecret = ephemeral.DeriveKeyMaterial(recipient.PublicKey);
            var ephemeralPublic = ephemeral.ExportSubjectPublicKeyInfo();
            try
            {
                var kek = HybridKeyEnvelope.CombineSecrets(mlKemSecret, ecdhSecret);
                try
                {
                    var wrapAad = HybridKeyEnvelope.BuildWrapAad(associatedData, kemCiphertext, ephemeralPublic);
                    var wrapped = Aes256GcmWrapV1Suite.Instance.Wrap(kek, dataEncryptionKey, wrapAad);
                    return HybridKeyEnvelope.Pack(kemCiphertext, ephemeralPublic, wrapped);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ecdhSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlKemSecret);
            CryptographicOperations.ZeroMemory(kemCiphertext);
        }
    }

    /// <inheritdoc />
    public byte[] Unwrap(
        ReadOnlySpan<byte> keyEncryptionKey,
        ReadOnlySpan<byte> wrapped,
        ReadOnlySpan<byte> associatedData = default)
    {
        EnsureSupported();
        if (!HybridKeyEnvelope.TryUnpack2(keyEncryptionKey, out var kemPrivate, out var ecdhPrivate))
        {
            throw new CryptographicException("The hybrid recipient private key envelope is malformed.");
        }

        if (!HybridKeyEnvelope.TryUnpack3(wrapped, out var kemCiphertext, out var ephemeralPublic, out var aesWrapped))
        {
            throw new CryptographicException("The hybrid wrapped key is malformed.");
        }

        using var kem = MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, kemPrivate);
        var mlKemSecret = kem.Decapsulate(kemCiphertext);
        try
        {
            using var recipient = ECDiffieHellman.Create();
            recipient.ImportPkcs8PrivateKey(ecdhPrivate, out _);
            using var ephemeral = ECDiffieHellman.Create();
            ephemeral.ImportSubjectPublicKeyInfo(ephemeralPublic, out _);
            var ecdhSecret = recipient.DeriveKeyMaterial(ephemeral.PublicKey);
            try
            {
                var kek = HybridKeyEnvelope.CombineSecrets(mlKemSecret, ecdhSecret);
                try
                {
                    var wrapAad = HybridKeyEnvelope.BuildWrapAad(associatedData, kemCiphertext, ephemeralPublic);
                    return Aes256GcmWrapV1Suite.Instance.Unwrap(kek, aesWrapped, wrapAad);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ecdhSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlKemSecret);
        }
    }

    private void EnsureSupported()
    {
        if (!IsSupported)
        {
            throw new UnsupportedCryptoSuiteException(
                "key wrap", (int)Id, "the platform crypto provider does not support ML-KEM-768.");
        }
    }
}
