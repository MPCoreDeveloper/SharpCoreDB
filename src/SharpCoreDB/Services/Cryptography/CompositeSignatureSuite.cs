// <copyright file="CompositeSignatureSuite.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;
#pragma warning disable SYSLIB5006 // .NET 11 CompositeMLDsa API is evaluation; capability-probed at runtime

/// <summary>
/// Composite ML-DSA-65 + ECDSA P-256 hybrid signature suite (identifier 2, issue #767, phase P4). Uses the
/// .NET 11 <see cref="CompositeMLDsa"/> built-in and probes platform support; unsupported platforms throw a
/// typed <see cref="UnsupportedCryptoSuiteException"/> rather than silently downgrading.
/// </summary>
public sealed class CompositeMlDsa65EcdsaP256V1Suite : ISignatureSuite
{
    private static readonly CompositeMLDsaAlgorithm Algorithm = CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256;

    /// <summary>Gets the singleton suite instance.</summary>
    public static CompositeMlDsa65EcdsaP256V1Suite Instance { get; } = new();

    private CompositeMlDsa65EcdsaP256V1Suite()
    {
    }

    /// <inheritdoc />
    public SignatureSuiteId Id => SignatureSuiteId.CompositeMlDsa65EcdsaP256V1;

    /// <inheritdoc />
    public bool IsSupported => CompositeMLDsa.IsAlgorithmSupported(Algorithm);

    /// <summary>Generates a composite signing key pair.</summary>
    /// <param name="publicKey">The encoded composite public key.</param>
    /// <param name="privateKey">The encoded composite private key.</param>
    public static void GenerateKeyPair(out byte[] publicKey, out byte[] privateKey)
    {
        EnsureSupported();
        using var key = CompositeMLDsa.GenerateKey(Algorithm);
        publicKey = key.ExportCompositeMLDsaPublicKey();
        privateKey = key.ExportCompositeMLDsaPrivateKey();
    }

    /// <inheritdoc />
    public byte[] Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> data)
    {
        EnsureSupported();
        using var key = CompositeMLDsa.ImportCompositeMLDsaPrivateKey(Algorithm, privateKey);
        return key.SignData(data.ToArray(), Array.Empty<byte>());
    }

    /// <inheritdoc />
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        EnsureSupported();
        using var key = CompositeMLDsa.ImportCompositeMLDsaPublicKey(Algorithm, publicKey);
        return key.VerifyData(data.ToArray(), signature.ToArray(), Array.Empty<byte>());
    }

    private static void EnsureSupported()
    {
        if (!Instance.IsSupported)
        {
            throw new UnsupportedCryptoSuiteException(
                "signature",
                (int)SignatureSuiteId.CompositeMlDsa65EcdsaP256V1,
                "the platform crypto provider does not support Composite ML-DSA-65 with ECDSA P-256.");
        }
    }
}
