// <copyright file="CryptoBootstrap.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Security.Cryptography;

/// <summary>
/// One key wrap inside a <see cref="CryptoBootstrap"/> (issue #767, format v3): the suite that wrapped the
/// data-encryption key, the KDF/salt parameters for a password wrap and the wrapped key blob. Wraps contain
/// only public material and wrapped keys, never the plaintext DEK.
/// </summary>
public sealed record CryptoWrapEntry
{
    /// <summary>Gets the suite that produced <see cref="WrappedKey"/>.</summary>
    public KeyWrapSuiteId WrapSuite { get; init; }

    /// <summary>Gets the KDF suite of a password wrap (ignored for non-password wraps).</summary>
    public KdfSuiteId KdfSuite { get; init; }

    /// <summary>Gets the KDF iteration count of a password wrap.</summary>
    public int Iterations { get; init; }

    /// <summary>Gets the KDF salt of a password wrap.</summary>
    public byte[] Salt { get; init; } = [];

    /// <summary>Gets the wrapped data-encryption key.</summary>
    public byte[] WrappedKey { get; init; } = [];

    /// <summary>Gets an optional recipient label/fingerprint (for example a key id or server name).</summary>
    public string Recipient { get; init; } = string.Empty;
}

/// <summary>
/// The authenticated plaintext crypto bootstrap of a v3 database (issue #767): closed numeric suite ids, a
/// random 16-byte file id, the data-key id and the wrap list. The record is serialized as a length-checked
/// TLV with a trailing SHA-256 checksum; every wrap's AEAD covers the bootstrap core bytes and that wrap's
/// own public metadata as AAD, so a modified suite id, key id, file id or wrap field fails closed.
/// </summary>
public sealed partial record CryptoBootstrap
{
    /// <summary>Magic bytes that start the serialized bootstrap: <c>SCCB</c>.</summary>
    public static ReadOnlySpan<byte> Magic => "SCCB"u8;

    /// <summary>Size of the bootstrap magic in bytes.</summary>
    public const int MagicSize = 4;

    /// <summary>Size of the random file id in bytes.</summary>
    public const int FileIdSize = 16;

    /// <summary>Size of the trailing SHA-256 checksum in bytes.</summary>
    public const int ChecksumSize = 32;

    /// <summary>Current bootstrap record version.</summary>
    public const ushort CurrentVersion = 1;

    /// <summary>Size of the fixed core (everything before the wrap entries).</summary>
    public const int CoreSize = 32;

    /// <summary>Key material mode: the caller supplies the raw 32-byte key (no wraps).</summary>
    public const byte KeyMaterialRaw = 0;

    /// <summary>Key material mode: the data key is wrapped in the wrap list.</summary>
    public const byte KeyMaterialWrapped = 1;

    /// <summary>Upper bound for a serialized bootstrap, to reject hostile length fields early.</summary>
    public const int MaxSerializedSize = 1_048_576;

    /// <summary>Gets the single-file format version this bootstrap belongs to (3 for the agile format).</summary>
    public ushort FormatVersion { get; init; } = 3;

    /// <summary>Gets the random per-file id bound into every frame's AAD.</summary>
    public byte[] FileId { get; init; } = [];

    /// <summary>Gets the active AEAD suite of the file.</summary>
    public AeadSuiteId AeadSuite { get; init; } = AeadSuiteId.Aes256GcmV1;

    /// <summary>Gets the default KDF suite of the file (used when a wrap omits it).</summary>
    public KdfSuiteId KdfSuite { get; init; } = KdfSuiteId.Pbkdf2Sha256V1;

    /// <summary>Gets the data-key id (DEK generation) bound into every frame's AAD.</summary>
    public ushort KeyId { get; init; } = 1;

    /// <summary>Gets the key-material mode (raw or wrapped).</summary>
    public byte KeyMaterialKind { get; init; } = KeyMaterialWrapped;

    /// <summary>Gets the key wraps that all unwrap the same data-encryption key.</summary>
    public IReadOnlyList<CryptoWrapEntry> Wraps { get; init; } = [];

    /// <summary>Serializes the bootstrap into core bytes plus wrap entries plus checksum.</summary>
    /// <returns>The serialized bootstrap.</returns>
    public byte[] Serialize()
    {
        ValidateShape();
        var core = new byte[CoreSize];
        WriteCore(core);
        var body = new List<byte>(CoreSize + 128);
        body.AddRange(core);
        foreach (var wrap in Wraps)
        {
            WriteWrap(body, wrap, includeWrappedKey: true);
        }

        var bodyBytes = body.ToArray();
        var result = new byte[bodyBytes.Length + ChecksumSize];
        bodyBytes.CopyTo(result, 0);
        SHA256.HashData(bodyBytes, result.AsSpan(bodyBytes.Length, ChecksumSize));
        return result;
    }

    /// <summary>
    /// Size of the bootstrap core that is bound into every wrap's AAD: magic, versions, file id, suite ids, key
    /// id and key-material kind. The wrap count is deliberately excluded so adding a recipient does not
    /// invalidate the existing wraps.
    /// </summary>
    public const int AssociatedDataCoreSize = 30;

    /// <summary>Builds the AAD that authenticates the core bytes plus one wrap's public metadata.</summary>
    /// <param name="wrap">The wrap entry whose AAD is built.</param>
    /// <returns>The associated data for the wrap AEAD.</returns>
    public byte[] BuildWrapAssociatedData(CryptoWrapEntry wrap)
    {
        var core = new byte[CoreSize];
        WriteCore(core);
        var metadata = new List<byte>(64);
        WriteWrap(metadata, wrap, includeWrappedKey: false);
        var aad = new byte[AssociatedDataCoreSize + metadata.Count];
        core.AsSpan(0, AssociatedDataCoreSize).CopyTo(aad);
        metadata.CopyTo(aad, AssociatedDataCoreSize);
        return aad;
    }
}
