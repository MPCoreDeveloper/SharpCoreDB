// <copyright file="CryptoSuiteRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

/// <summary>
/// The closed registry of crypto suites (issue #767). Numeric identifiers found in files are resolved here
/// and nowhere else: there is no dynamic loading and no lookup by algorithm name. Unknown identifiers throw
/// <see cref="UnknownCryptoSuiteException"/>; suites the platform provider cannot run throw
/// <see cref="UnsupportedCryptoSuiteException"/>.
/// </summary>
public static class CryptoSuiteRegistry
{
    private static readonly Dictionary<AeadSuiteId, IAeadSuite> AeadSuites = new()
    {
        [AeadSuiteId.Aes256GcmV1] = Aes256GcmV1Suite.Instance,
        [AeadSuiteId.ChaCha20Poly1305V1] = ChaCha20Poly1305V1Suite.Instance,
    };

    private static readonly Dictionary<KdfSuiteId, IKdfSuite> KdfSuites = new()
    {
        [KdfSuiteId.Pbkdf2Sha256V1] = Pbkdf2Sha256V1Suite.Instance,
        [KdfSuiteId.Pbkdf2Sha512V1] = Pbkdf2Sha512V1Suite.Instance,
        [KdfSuiteId.HkdfSha256V1] = HkdfSha256V1Suite.Instance,
    };

    private static readonly Dictionary<KeyWrapSuiteId, IKeyWrapSuite> KeyWrapSuites = new()
    {
        [KeyWrapSuiteId.Aes256GcmWrapV1] = Aes256GcmWrapV1Suite.Instance,
        [KeyWrapSuiteId.HybridMlKem768EcdhP256WrapV1] = HybridMlKem768EcdhP256WrapV1Suite.Instance,
    };

    private static readonly Dictionary<SignatureSuiteId, ISignatureSuite> SignatureSuites = new()
    {
        [SignatureSuiteId.EcdsaP256Sha256V1] = EcdsaP256Sha256V1Suite.Instance,
        [SignatureSuiteId.CompositeMlDsa65EcdsaP256V1] = CompositeMlDsa65EcdsaP256V1Suite.Instance,
    };

    private static readonly Dictionary<HashSuiteId, IHashSuite> HashSuites = new()
    {
        [HashSuiteId.Sha256V1] = Sha256HashSuite.Instance,
        [HashSuiteId.Sha512V1] = Sha512HashSuite.Instance,
    };

    /// <summary>Gets the registered AEAD suite identifiers.</summary>
    public static IReadOnlyCollection<AeadSuiteId> RegisteredAeadSuites => AeadSuites.Keys;

    /// <summary>Gets the registered KDF suite identifiers.</summary>
    public static IReadOnlyCollection<KdfSuiteId> RegisteredKdfSuites => KdfSuites.Keys;

    /// <summary>Gets the registered key-wrap suite identifiers.</summary>
    public static IReadOnlyCollection<KeyWrapSuiteId> RegisteredKeyWrapSuites => KeyWrapSuites.Keys;

    /// <summary>Gets the registered signature suite identifiers.</summary>
    public static IReadOnlyCollection<SignatureSuiteId> RegisteredSignatureSuites => SignatureSuites.Keys;

    /// <summary>Gets the registered hash suite identifiers.</summary>
    public static IReadOnlyCollection<HashSuiteId> RegisteredHashSuites => HashSuites.Keys;

    /// <summary>Gets a value indicating whether <paramref name="id"/> is a known AEAD suite.</summary>
    /// <param name="id">The AEAD suite identifier.</param>
    public static bool IsKnownAead(AeadSuiteId id) => AeadSuites.ContainsKey(id);

    /// <summary>Gets a value indicating whether <paramref name="id"/> is a known KDF suite.</summary>
    /// <param name="id">The KDF suite identifier.</param>
    public static bool IsKnownKdf(KdfSuiteId id) => KdfSuites.ContainsKey(id);

    /// <summary>Tries to resolve an AEAD suite without requiring platform support.</summary>
    /// <param name="id">The AEAD suite identifier.</param>
    /// <param name="suite">The resolved suite when known.</param>
    /// <returns><see langword="true"/> when the identifier is registered.</returns>
    public static bool TryGetAead(AeadSuiteId id, out IAeadSuite? suite) => AeadSuites.TryGetValue(id, out suite);

    /// <summary>Resolves an AEAD suite and verifies that the platform can use it.</summary>
    /// <param name="id">The AEAD suite identifier.</param>
    /// <returns>The supported suite.</returns>
    public static IAeadSuite RequireAead(AeadSuiteId id) =>
        Require(AeadSuites, id, "AEAD", static suite => suite.IsSupported);

    /// <summary>Resolves a KDF suite and verifies that the platform can use it.</summary>
    /// <param name="id">The KDF suite identifier.</param>
    /// <returns>The supported suite.</returns>
    public static IKdfSuite RequireKdf(KdfSuiteId id) =>
        Require(KdfSuites, id, "KDF", static suite => suite.IsSupported);

    /// <summary>Resolves a key-wrap suite and verifies that the platform can use it.</summary>
    /// <param name="id">The key-wrap suite identifier.</param>
    /// <returns>The supported suite.</returns>
    public static IKeyWrapSuite RequireKeyWrap(KeyWrapSuiteId id) =>
        Require(KeyWrapSuites, id, "key wrap", static suite => suite.IsSupported);

    /// <summary>
    /// Resolves a key-wrap suite when the platform supports it; returns null for a known but unsupported suite
    /// (and throws for an unknown id).
    /// </summary>
    /// <param name="id">The key-wrap suite identifier.</param>
    /// <returns>The suite, or null when the platform does not support it.</returns>
    public static IKeyWrapSuite? RequireKeyWrapIfSupported(KeyWrapSuiteId id)
    {
        if (!KeyWrapSuites.TryGetValue(id, out var suite))
        {
            throw new UnknownCryptoSuiteException("key wrap", (int)id);
        }

        return suite.IsSupported ? suite : null;
    }

    /// <summary>
    /// Resolves a signature suite when the platform supports it; returns null for a known but unsupported suite
    /// (and throws for an unknown id).
    /// </summary>
    /// <param name="id">The signature suite identifier.</param>
    /// <returns>The suite, or null when the platform does not support it.</returns>
    public static ISignatureSuite? RequireSignatureIfSupported(SignatureSuiteId id)
    {
        if (!SignatureSuites.TryGetValue(id, out var suite))
        {
            throw new UnknownCryptoSuiteException("signature", (int)id);
        }

        return suite.IsSupported ? suite : null;
    }

    /// <summary>Resolves a signature suite and verifies that the platform can use it.</summary>
    /// <param name="id">The signature suite identifier.</param>
    /// <returns>The supported suite.</returns>
    public static ISignatureSuite RequireSignature(SignatureSuiteId id) =>
        Require(SignatureSuites, id, "signature", static suite => suite.IsSupported);

    /// <summary>Resolves a hash suite.</summary>
    /// <param name="id">The hash suite identifier.</param>
    /// <returns>The hash suite.</returns>
    public static IHashSuite RequireHash(HashSuiteId id) =>
        Require(HashSuites, id, "hash", static _ => true);

    private static TSuite Require<TId, TSuite>(
        Dictionary<TId, TSuite> suites,
        TId id,
        string kind,
        Func<TSuite, bool> isSupported)
        where TId : struct, Enum
    {
        if (!suites.TryGetValue(id, out var suite))
        {
            throw new UnknownCryptoSuiteException(kind, Convert.ToInt32(id));
        }

        if (!isSupported(suite))
        {
            throw new UnsupportedCryptoSuiteException(
                kind,
                Convert.ToInt32(id),
                "the platform crypto provider does not support it.");
        }

        return suite;
    }
}
