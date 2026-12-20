// <copyright file="KdfSuites.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;
using System.Text;

/// <summary>PBKDF2-HMAC-SHA256 suite (identifier 1): the legacy password KDF.</summary>
public sealed class Pbkdf2Sha256V1Suite : IKdfSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static Pbkdf2Sha256V1Suite Instance { get; } = new();

    private Pbkdf2Sha256V1Suite()
    {
    }

    /// <inheritdoc />
    public KdfSuiteId Id => KdfSuiteId.Pbkdf2Sha256V1;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public byte[] DeriveKey(
        ReadOnlySpan<byte> inputKeyMaterial,
        ReadOnlySpan<byte> salt,
        KdfParameters parameters,
        int outputLength)
    {
        parameters.Validate();
        if (outputLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLength), "The derived key must have at least one byte.");
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            inputKeyMaterial,
            salt,
            parameters.Iterations,
            HashAlgorithmName.SHA256,
            outputLength);
    }
}

/// <summary>PBKDF2-HMAC-SHA512 suite (identifier 2).</summary>
public sealed class Pbkdf2Sha512V1Suite : IKdfSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static Pbkdf2Sha512V1Suite Instance { get; } = new();

    private Pbkdf2Sha512V1Suite()
    {
    }

    /// <inheritdoc />
    public KdfSuiteId Id => KdfSuiteId.Pbkdf2Sha512V1;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public byte[] DeriveKey(
        ReadOnlySpan<byte> inputKeyMaterial,
        ReadOnlySpan<byte> salt,
        KdfParameters parameters,
        int outputLength)
    {
        parameters.Validate();
        if (outputLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLength), "The derived key must have at least one byte.");
        }

        return Rfc2898DeriveBytes.Pbkdf2(
            inputKeyMaterial,
            salt,
            parameters.Iterations,
            HashAlgorithmName.SHA512,
            outputLength);
    }
}

/// <summary>
/// HKDF-SHA256 suite (identifier 3): expands input key material into per-file subkeys and hybrid-wrap keys.
/// The domain-separation context is <see cref="KdfParameters.Info"/>.
/// </summary>
public sealed class HkdfSha256V1Suite : IKdfSuite
{
    /// <summary>Gets the singleton suite instance.</summary>
    public static HkdfSha256V1Suite Instance { get; } = new();

    private HkdfSha256V1Suite()
    {
    }

    /// <inheritdoc />
    public KdfSuiteId Id => KdfSuiteId.HkdfSha256V1;

    /// <inheritdoc />
    public bool IsSupported => true;

    /// <inheritdoc />
    public byte[] DeriveKey(
        ReadOnlySpan<byte> inputKeyMaterial,
        ReadOnlySpan<byte> salt,
        KdfParameters parameters,
        int outputLength)
    {
        if (outputLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLength), "The derived key must have at least one byte.");
        }

        var output = new byte[outputLength];
        var info = string.IsNullOrEmpty(parameters.Info)
            ? ReadOnlySpan<byte>.Empty
            : Encoding.UTF8.GetBytes(parameters.Info);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, inputKeyMaterial, output, salt, info);
        return output;
    }
}
