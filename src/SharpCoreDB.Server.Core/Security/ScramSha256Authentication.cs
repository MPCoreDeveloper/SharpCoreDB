// <copyright file="ScramSha256Authentication.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core.Security;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Stored SCRAM-SHA-256 verifier material. The server never needs the plaintext password to complete a SASL
/// exchange when this material is available.
/// </summary>
public sealed record ScramSha256Credential(int Iterations, byte[] Salt, byte[] StoredKey, byte[] ServerKey);

/// <summary>
/// SCRAM-SHA-256 verifier creation, storage parsing and proof verification (RFC 5802 and RFC 7677).
/// </summary>
public static class ScramSha256
{
    /// <summary>The only SASL mechanism the PostgreSQL wire listener offers.</summary>
    public const string Mechanism = "SCRAM-SHA-256";

    /// <summary>Default iteration count for a newly generated SCRAM verifier.</summary>
    public const int DefaultIterations = 4096;

    private const string VerifierPrefix = "SCRAM-SHA-256";
    private const string Pbkdf2Prefix = "pbkdf2-sha256";
    private const int MinIterations = 1000;
    private const int MaxIterations = 10_000_000;
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int MaxNonceLength = 512;
    private const int MaxSaltLength = 1024;
    private const int MaxAttributeMessageLength = 2048;

    private static readonly byte[] ClientKeyLabel = "Client Key"u8.ToArray();
    private static readonly byte[] ServerKeyLabel = "Server Key"u8.ToArray();

    /// <summary>
    /// Creates a PostgreSQL-compatible SCRAM-SHA-256 verifier string:
    /// <c>SCRAM-SHA-256$&lt;iterations&gt;:&lt;salt-base64&gt;$&lt;stored-key-base64&gt;:&lt;server-key-base64&gt;</c>.
    /// </summary>
    /// <param name="password">The plaintext password.</param>
    /// <param name="iterations">PBKDF2 iteration count (default 4096).</param>
    /// <returns>The encoded verifier.</returns>
    public static string CreateVerifier(string password, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ValidateIterations(iterations);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var saltedPassword = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);
        var (storedKey, serverKey) = DeriveStoredAndServerKeys(saltedPassword);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{VerifierPrefix}${iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}");
    }

    /// <summary>Parses a configured SCRAM-SHA-256 verifier.</summary>
    /// <param name="encoded">The verifier string.</param>
    /// <param name="credential">The parsed verifier when valid.</param>
    /// <returns><see langword="true"/> when the verifier is valid.</returns>
    public static bool TryParseVerifier(string? encoded, out ScramSha256Credential credential)
    {
        credential = null!;
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var parts = encoded.Trim().Split('$');
        if (parts.Length != 3 || !parts[0].Equals(VerifierPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var iterationAndSalt = parts[1].Split(':');
        var keys = parts[2].Split(':');
        if (iterationAndSalt.Length != 2 || keys.Length != 2 ||
            !int.TryParse(iterationAndSalt[0], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) ||
            iterations < MinIterations || iterations > MaxIterations)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(iterationAndSalt[1]);
            var storedKey = Convert.FromBase64String(keys[0]);
            var serverKey = Convert.FromBase64String(keys[1]);
            if (salt.Length == 0 || salt.Length > MaxSaltLength ||
                storedKey.Length != KeySize || serverKey.Length != KeySize)
            {
                return false;
            }

            credential = new ScramSha256Credential(iterations, salt, storedKey, serverKey);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Derives SCRAM-SHA-256 keys from an existing PBKDF2-SHA256 password hash. Because that hash is the
    /// SCRAM salted password, existing configured users can authenticate with SCRAM without a plaintext password.
    /// </summary>
    /// <param name="configuredHash">A <c>pbkdf2-sha256$...</c> hash.</param>
    /// <param name="credential">The derived credential when the hash is valid.</param>
    /// <returns><see langword="true"/> when the PBKDF2 hash can be used as a SCRAM verifier.</returns>
    public static bool TryDeriveFromPbkdf2Hash(string? configuredHash, out ScramSha256Credential credential)
    {
        credential = null!;
        if (string.IsNullOrWhiteSpace(configuredHash))
        {
            return false;
        }

        var parts = configuredHash.Trim().Split('$');
        if (parts.Length != 4 || !parts[0].Equals(Pbkdf2Prefix, StringComparison.Ordinal) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) ||
            iterations < MinIterations || iterations > MaxIterations)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var saltedPassword = Convert.FromBase64String(parts[3]);
            if (salt.Length == 0 || salt.Length > MaxSaltLength || saltedPassword.Length == 0)
            {
                return false;
            }

            var (storedKey, serverKey) = DeriveStoredAndServerKeys(saltedPassword);
            credential = new ScramSha256Credential(iterations, salt, storedKey, serverKey);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies a SCRAM client proof and computes the server signature used in the server-final message.
    /// </summary>
    /// <param name="credential">The configured verifier material.</param>
    /// <param name="authMessage">The RFC 5802 authentication message.</param>
    /// <param name="clientProof">The decoded client proof (32 bytes).</param>
    /// <param name="serverSignature">The decoded server signature when verification succeeds.</param>
    /// <returns><see langword="true"/> when the client proof is valid.</returns>
    public static bool VerifyClientProof(
        ScramSha256Credential credential,
        string authMessage,
        byte[] clientProof,
        out byte[] serverSignature)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(clientProof);
        serverSignature = [];
        if (clientProof.Length != KeySize)
        {
            return false;
        }

        var authBytes = Encoding.UTF8.GetBytes(authMessage);
        var clientSignature = HMACSHA256.HashData(credential.StoredKey, authBytes);
        Span<byte> recoveredClientKey = stackalloc byte[KeySize];
        for (var i = 0; i < KeySize; i++)
        {
            recoveredClientKey[i] = (byte)(clientProof[i] ^ clientSignature[i]);
        }

        var computedStoredKey = SHA256.HashData(recoveredClientKey);
        if (!CryptographicOperations.FixedTimeEquals(computedStoredKey, credential.StoredKey))
        {
            return false;
        }

        serverSignature = HMACSHA256.HashData(credential.ServerKey, authBytes);
        return true;
    }

    /// <summary>Creates a random verifier for users that do not have one (avoids user-enumeration timing).</summary>
    /// <returns>A random credential used to complete the exchange before rejecting the login.</returns>
    public static ScramSha256Credential CreateDummyCredential()
        => new(
            DefaultIterations,
            RandomNumberGenerator.GetBytes(SaltSize),
            RandomNumberGenerator.GetBytes(KeySize),
            RandomNumberGenerator.GetBytes(KeySize));

    /// <summary>Parses a SCRAM client-first-message (RFC 5802 §7).</summary>
    internal static bool TryParseClientFirstMessage(
        string? message,
        out ScramClientFirstMessage parsed,
        out string error)
    {
        parsed = null!;
        error = string.Empty;
        if (string.IsNullOrEmpty(message) || message.Length > MaxAttributeMessageLength)
        {
            error = "invalid client-first length";
            return false;
        }

        var firstComma = message.IndexOf(',');
        if (firstComma < 1)
        {
            error = "missing GS2 header";
            return false;
        }

        var gs2Flag = message[..firstComma];
        if (gs2Flag is not ("n" or "y"))
        {
            error = "unsupported channel binding";
            return false;
        }

        var secondComma = message.IndexOf(',', firstComma + 1);
        if (secondComma < 0)
        {
            error = "malformed GS2 header";
            return false;
        }

        var authzid = message[(firstComma + 1)..secondComma];
        if (authzid.Length > 0 && !authzid.StartsWith("a=", StringComparison.Ordinal))
        {
            error = "malformed GS2 authzid";
            return false;
        }

        var bare = message[(secondComma + 1)..];
        if (bare.Length == 0 || !TryParseAttributes(bare, out var attributes, out error))
        {
            return false;
        }

        if (attributes.ContainsKey('m'))
        {
            error = "unsupported mandatory extension";
            return false;
        }

        if (!attributes.ContainsKey('n') ||
            !attributes.TryGetValue('r', out var nonce) ||
            !IsValidNonce(nonce))
        {
            error = "missing or invalid nonce";
            return false;
        }

        parsed = new ScramClientFirstMessage(message[..(secondComma + 1)], bare, nonce);
        return true;
    }

    /// <summary>Parses a SCRAM client-final-message (RFC 5802 §7).</summary>
    internal static bool TryParseClientFinalMessage(
        string? message,
        out ScramClientFinalMessage parsed,
        out string error)
    {
        parsed = null!;
        error = string.Empty;
        if (string.IsNullOrEmpty(message) || message.Length > MaxAttributeMessageLength)
        {
            error = "invalid client-final length";
            return false;
        }

        var proofMarker = message.LastIndexOf(",p=", StringComparison.Ordinal);
        if (proofMarker <= 0)
        {
            error = "missing proof";
            return false;
        }

        var withoutProof = message[..proofMarker];
        var proofText = message[(proofMarker + 3)..];
        if (proofText.Length == 0 || proofText.Contains(','))
        {
            error = "malformed proof";
            return false;
        }

        byte[] proof;
        try
        {
            proof = Convert.FromBase64String(proofText);
        }
        catch (FormatException)
        {
            error = "malformed proof encoding";
            return false;
        }

        if (proof.Length != KeySize || !TryParseAttributes(withoutProof, out var attributes, out error))
        {
            return false;
        }

        if (!attributes.TryGetValue('c', out var channelBinding) || channelBinding.Length == 0 ||
            !attributes.TryGetValue('r', out var nonce) || !IsValidNonce(nonce))
        {
            error = "missing channel binding or nonce";
            return false;
        }

        parsed = new ScramClientFinalMessage(channelBinding, nonce, withoutProof, proof);
        return true;
    }

    private static bool TryParseAttributes(string message, out Dictionary<char, string> attributes, out string error)
    {
        attributes = [];
        error = string.Empty;
        if (message.Length == 0 || message.Length > MaxAttributeMessageLength)
        {
            error = "invalid attribute length";
            return false;
        }

        var parts = message.Split(',');
        foreach (var part in parts)
        {
            if (part.Length < 2 || part[1] != '=' || part[0] is ',' or '=')
            {
                error = "malformed attribute";
                return false;
            }

            if (!attributes.TryAdd(part[0], part[2..]))
            {
                error = "duplicate attribute";
                return false;
            }
        }

        return true;
    }

    private static bool IsValidNonce(string nonce)
    {
        if (nonce.Length is < 1 or > MaxNonceLength)
        {
            return false;
        }

        foreach (var character in nonce)
        {
            if (character is < '!' or > '~' or ',')
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateIterations(int iterations)
    {
        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations));
        }
    }

    private static (byte[] StoredKey, byte[] ServerKey) DeriveStoredAndServerKeys(ReadOnlySpan<byte> saltedPassword)
    {
        var clientKey = HMACSHA256.HashData(saltedPassword, ClientKeyLabel);
        var storedKey = SHA256.HashData(clientKey);
        var serverKey = HMACSHA256.HashData(saltedPassword, ServerKeyLabel);
        return (storedKey, serverKey);
    }
}

internal sealed record ScramClientFirstMessage(string Gs2Header, string ClientFirstBare, string Nonce);

internal sealed record ScramClientFinalMessage(string ChannelBinding, string Nonce, string WithoutProof, byte[] Proof);
