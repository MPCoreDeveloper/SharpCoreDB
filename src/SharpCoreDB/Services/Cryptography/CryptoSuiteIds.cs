// <copyright file="CryptoSuiteIds.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>
/// Closed numeric identifiers of the authenticated-encryption suites (issue #767). The identifiers are
/// data in a file's crypto bootstrap; an unknown identifier fails closed and is never resolved by name.
/// </summary>
public enum AeadSuiteId : byte
{
    /// <summary>AES-256-GCM with a 12-byte nonce and a 16-byte tag (legacy wire format).</summary>
    Aes256GcmV1 = 1,

    /// <summary>ChaCha20-Poly1305 with a 12-byte nonce and a 16-byte tag (RFC 8439).</summary>
    ChaCha20Poly1305V1 = 2,
}

/// <summary>Closed numeric identifiers of the key-derivation suites (issue #767).</summary>
public enum KdfSuiteId : byte
{
    /// <summary>PBKDF2-HMAC-SHA256 (legacy password KDF).</summary>
    Pbkdf2Sha256V1 = 1,

    /// <summary>PBKDF2-HMAC-SHA512.</summary>
    Pbkdf2Sha512V1 = 2,

    /// <summary>HKDF-SHA256 (used for per-file subkeys and hybrid combiners).</summary>
    HkdfSha256V1 = 3,
}

/// <summary>Closed numeric identifiers of the key-wrapping suites (issue #767).</summary>
public enum KeyWrapSuiteId : byte
{
    /// <summary>AES-256-GCM key wrap: [nonce(12)][wrapped key][tag(16)] (legacy wire format).</summary>
    Aes256GcmWrapV1 = 1,

    /// <summary>Hybrid ML-KEM-768 + ECDH P-256 wrap combined through HKDF-SHA256.</summary>
    HybridMlKem768EcdhP256WrapV1 = 2,
}

/// <summary>Closed numeric identifiers of the signature suites (issue #767).</summary>
public enum SignatureSuiteId : byte
{
    /// <summary>ECDSA over NIST P-256 with SHA-256.</summary>
    EcdsaP256Sha256V1 = 1,

    /// <summary>Composite ML-DSA-65 + ECDSA P-256 hybrid signature.</summary>
    CompositeMlDsa65EcdsaP256V1 = 2,
}

/// <summary>Closed numeric identifiers of the hash suites (issue #767).</summary>
public enum HashSuiteId : byte
{
    /// <summary>SHA-256 (legacy manifest/artifact fingerprint).</summary>
    Sha256V1 = 1,

    /// <summary>SHA-512.</summary>
    Sha512V1 = 2,
}
