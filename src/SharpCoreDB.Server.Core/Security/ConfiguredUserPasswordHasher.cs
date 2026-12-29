// <copyright file="ConfiguredUserPasswordHasher.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Server.Core.Security;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Versioned PHC-style password hashes for configured server users (issue #767, phase P5):
/// <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;salt-base64&gt;$&lt;hash-base64&gt;</c>. Legacy unsalted SHA-256 hex
/// hashes keep authenticating during the compatibility window; new hashes use the versioned format.
/// </summary>
public static class ConfiguredUserPasswordHasher
{
    private const string Prefix = "pbkdf2-sha256";
    private const int Iterations = Constants.CryptoConstants.PBKDF2_ITERATIONS;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>Creates a versioned PHC-style hash for a new or rotated configured user password.</summary>
    /// <param name="password">The plaintext password.</param>
    /// <returns>The encoded hash record.</returns>
    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Prefix}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>
    /// Gets the SCRAM-SHA-256 verifier material for a configured user. An explicit
    /// <see cref="UserConfiguration.ScramVerifier"/> is preferred; otherwise a versioned PBKDF2-SHA256 hash is
    /// converted directly because its derived bytes are the SCRAM salted password. Legacy unsalted SHA-256 hashes
    /// cannot produce a SCRAM verifier.
    /// </summary>
    /// <param name="user">The configured user.</param>
    /// <param name="credential">The verifier material when available.</param>
    /// <returns><see langword="true"/> when SCRAM-SHA-256 authentication can be completed for the user.</returns>
    public static bool TryGetScramCredential(UserConfiguration user, out ScramSha256Credential credential)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (!string.IsNullOrWhiteSpace(user.ScramVerifier))
        {
            return ScramSha256.TryParseVerifier(user.ScramVerifier, out credential);
        }

        return ScramSha256.TryDeriveFromPbkdf2Hash(user.PasswordHash, out credential);
    }

    /// <summary>Verifies a password against a versioned PHC hash or a legacy SHA-256 hex hash.</summary>
    /// <param name="password">The plaintext password.</param>
    /// <param name="configuredHash">The configured hash record.</param>
    /// <returns><see langword="true"/> when the password matches.</returns>
    public static bool Verify(string password, string? configuredHash)
    {
        if (string.IsNullOrWhiteSpace(configuredHash) || string.IsNullOrEmpty(password))
        {
            return false;
        }

        var trimmed = configuredHash.Trim();
        return trimmed.StartsWith(Prefix + "$", StringComparison.Ordinal)
            ? VerifyPhc(password, trimmed)
            : VerifyLegacySha256(password, trimmed);
    }

    private static bool VerifyPhc(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 4 ||
            !int.TryParse(parts[1], out var iterations) ||
            iterations < 1000 || iterations > 10_000_000)
        {
            return false;
        }

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0 || expected.Length == 0)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool VerifyLegacySha256(string password, string configuredHash)
    {
        var computed = Encoding.ASCII.GetBytes(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(password))));
        var configured = Encoding.ASCII.GetBytes(configuredHash.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(computed, configured);
    }
}
