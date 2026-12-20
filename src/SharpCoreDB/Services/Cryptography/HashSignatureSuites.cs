// <copyright file="HashSignatureSuites.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

internal static class HashSuiteHelper
{
    public static byte[] Compute(ReadOnlySpan<byte> data, bool sha512) =>
        sha512 ? SHA512.HashData(data) : SHA256.HashData(data);

    public static int ComputeInto(ReadOnlySpan<byte> data, Span<byte> destination, int expectedSize, bool sha512)
    {
        if (destination.Length < expectedSize)
        {
            throw new ArgumentException("Destination buffer is too small for the hash.", nameof(destination));
        }

        if (sha512)
        {
            SHA512.HashData(data, destination);
        }
        else
        {
            SHA256.HashData(data, destination);
        }

        return expectedSize;
    }
}

/// <summary>SHA-256 hash suite (identifier 1).</summary>
public sealed class Sha256HashSuite : IHashSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static Sha256HashSuite Instance { get; } = new();

    private Sha256HashSuite()
    {
    }

    /// <inheritdoc />
    public HashSuiteId Id => HashSuiteId.Sha256V1;

    /// <inheritdoc />
    public int HashSizeBytes => 32;

    /// <inheritdoc />
    public byte[] ComputeHash(ReadOnlySpan<byte> data) => HashSuiteHelper.Compute(data, sha512: false);

    /// <inheritdoc />
    public int ComputeHash(ReadOnlySpan<byte> data, Span<byte> destination) =>
        HashSuiteHelper.ComputeInto(data, destination, HashSizeBytes, sha512: false);
}

/// <summary>SHA-512 hash suite (identifier 2).</summary>
public sealed class Sha512HashSuite : IHashSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static Sha512HashSuite Instance { get; } = new();

    private Sha512HashSuite()
    {
    }

    /// <inheritdoc />
    public HashSuiteId Id => HashSuiteId.Sha512V1;

    /// <inheritdoc />
    public int HashSizeBytes => 64;

    /// <inheritdoc />
    public byte[] ComputeHash(ReadOnlySpan<byte> data) => HashSuiteHelper.Compute(data, sha512: true);

    /// <inheritdoc />
    public int ComputeHash(ReadOnlySpan<byte> data, Span<byte> destination) =>
        HashSuiteHelper.ComputeInto(data, destination, HashSizeBytes, sha512: true);
}

/// <summary>ECDSA P-256 with SHA-256 signature suite (identifier 1).</summary>
public sealed class EcdsaP256Sha256V1Suite : ISignatureSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static EcdsaP256Sha256V1Suite Instance { get; } = new();

    private EcdsaP256Sha256V1Suite()
    {
    }

    /// <inheritdoc />
    public SignatureSuiteId Id => SignatureSuiteId.EcdsaP256Sha256V1;

    /// <inheritdoc />
    public bool IsSupported => EcdsaSupported;

    private static readonly bool EcdsaSupported = ProbeEcdsa();

    /// <inheritdoc />
    public byte[] Sign(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> data)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ecdsa.ImportPkcs8PrivateKey(privateKey, out _);
        return ecdsa.SignData(data, HashAlgorithmName.SHA256);
    }

    /// <inheritdoc />
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256);
    }

    private static bool ProbeEcdsa()
    {
        try
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException)
        {
            return false;
        }
    }
}