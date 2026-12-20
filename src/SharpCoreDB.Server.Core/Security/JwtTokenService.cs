// <copyright file="JwtTokenService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>
/// Produces and validates JWT bearer tokens for gRPC clients.
/// C# 15: Primary constructor with immutable fields.
/// </summary>
public sealed class JwtTokenService
{
    private readonly IReadOnlyDictionary<string, string> _signingKeys;
    private readonly string _activeKeyId;
    private readonly int _expirationHours;
    private readonly bool _allowLegacyTokens;
    private const string DefaultKeyId = "default";
    private readonly JwtSecurityTokenHandler _tokenHandler = new();

    /// <summary>Initializes a service with a single signing key (the legacy constructor; key id "default").</summary>
    /// <param name="secretKey">The HMAC signing secret.</param>
    /// <param name="expirationHours">Token expiration in hours.</param>
    /// <param name="allowLegacyTokens">Whether tokens without a <c>kid</c> header are validated with the default key.</param>
    public JwtTokenService(string secretKey, int expirationHours = 24, bool allowLegacyTokens = true)
        : this(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DefaultKeyId] = secretKey ?? throw new ArgumentNullException(nameof(secretKey)),
            },
            DefaultKeyId,
            expirationHours,
            allowLegacyTokens)
    {
    }

    /// <summary>
    /// Initializes a service with a signing-key ring for rotation (issue #767, phase P5): new tokens are signed
    /// with <paramref name="activeKeyId"/> and carry it as <c>kid</c>; validation accepts any key in the ring.
    /// </summary>
    /// <param name="signingKeys">The key ring (key id to HMAC secret).</param>
    /// <param name="activeKeyId">The key id used for new tokens.</param>
    /// <param name="expirationHours">Token expiration in hours.</param>
    /// <param name="allowLegacyTokens">Whether tokens without a <c>kid</c> header are validated with the legacy ("default") key.</param>
    public JwtTokenService(
        IReadOnlyDictionary<string, string> signingKeys,
        string activeKeyId,
        int expirationHours = 24,
        bool allowLegacyTokens = true)
    {
        ArgumentNullException.ThrowIfNull(signingKeys);
        ArgumentException.ThrowIfNullOrWhiteSpace(activeKeyId);
        if (signingKeys.Count == 0 || !signingKeys.ContainsKey(activeKeyId))
        {
            throw new ArgumentException("The signing key ring must contain the active key id.", nameof(signingKeys));
        }

        _signingKeys = new Dictionary<string, string>(signingKeys, StringComparer.Ordinal);
        _activeKeyId = activeKeyId;
        _expirationHours = expirationHours;
        _allowLegacyTokens = allowLegacyTokens;
    }

    /// <summary>
    /// Generates a new JWT token for the specified username and session.
    /// </summary>
    public string GenerateToken(
        string username,
        string sessionId,
        string? roles = null,
        JwtTenantScope? tenantScope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var key = Encoding.ASCII.GetBytes(_signingKeys[_activeKeyId]);
        var signingCredentials = new SigningCredentials(
            new SymmetricSecurityKey(key) { KeyId = _activeKeyId },
            SecurityAlgorithms.HmacSha256Signature);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, username),
            new("session_id", sessionId),
            new("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
        };

        if (!string.IsNullOrWhiteSpace(roles))
        {
            foreach (var role in roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
        }

        if (tenantScope is not null)
        {
            claims.AddRange(BuildTenantScopeClaims(tenantScope));
        }

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(_expirationHours),
            SigningCredentials = signingCredentials,
            Audience = "sharpcoredb-server",
            Issuer = "sharpcoredb-server",
        };

        var token = _tokenHandler.CreateToken(tokenDescriptor);
        return _tokenHandler.WriteToken(token);
    }

    /// <summary>
    /// Validates and extracts claims from a JWT token.
    /// </summary>
    public ClaimsPrincipal ValidateToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        try
        {
            var parsed = _tokenHandler.ReadJwtToken(token);
            var keyId = parsed.Header.Kid;
            if (string.IsNullOrEmpty(keyId))
            {
                if (!_allowLegacyTokens || !_signingKeys.TryGetValue(DefaultKeyId, out _))
                {
                    throw new SecurityTokenInvalidSignatureException("Token has no key id and legacy tokens are not accepted.");
                }

                keyId = DefaultKeyId;
            }
            else if (!_signingKeys.ContainsKey(keyId))
            {
                throw new SecurityTokenInvalidSignatureException($"Token signing key '{keyId}' is not in the key ring.");
            }

            var key = Encoding.ASCII.GetBytes(_signingKeys[keyId]);
            var tokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(key) { KeyId = keyId },
                ValidateIssuer = true,
                ValidIssuer = "sharpcoredb-server",
                ValidateAudience = true,
                ValidAudience = "sharpcoredb-server",
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            };

            var principal = _tokenHandler.ValidateToken(token, tokenValidationParameters, out var validatedToken);

            if (validatedToken is not JwtSecurityToken jwtToken ||
                !jwtToken.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new SecurityTokenInvalidSignatureException("Token signature validation failed");
            }

            ValidateTenantScopeClaims(principal);
            return principal;
        }
        catch (SecurityTokenException ex)
        {
            throw new SecurityTokenValidationException($"Token validation failed: {ex.Message}", ex);
        }
        catch (ArgumentException ex)
        {
            throw new SecurityTokenValidationException($"Token validation failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Extracts the session ID from a JWT token.
    /// </summary>
    public string? GetSessionIdFromToken(ClaimsPrincipal principal)
    {
        return principal?.FindFirst("session_id")?.Value;
    }

    /// <summary>
    /// Extracts the username from a JWT token.
    /// </summary>
    public string? GetUsernameFromToken(ClaimsPrincipal principal)
    {
        return principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }

    private static IReadOnlyList<Claim> BuildTenantScopeClaims(JwtTenantScope tenantScope)
    {
        var builder = TenantAwareTokenService
            .CreateClaimsBuilder()
            .WithTenantId(tenantScope.TenantId)
            .WithAllowedDatabases([..tenantScope.AllowedDatabases])
            .WithDatabasePermissions(tenantScope.Permissions)
            .WithScopeVersion(tenantScope.ScopeVersion);

        return [.. builder.Build()];
    }

    private void ValidateTenantScopeClaims(ClaimsPrincipal principal)
    {
        var scopeVersion = principal.GetScopeVersion();
        var tenantId = principal.GetTenantId();
        var allowedDatabases = principal.GetAllowedDatabases();

        var hasTenantScopeData = !string.IsNullOrWhiteSpace(tenantId) || allowedDatabases.Count > 0;

        if (string.IsNullOrWhiteSpace(scopeVersion))
        {
            if (hasTenantScopeData)
            {
                throw new SecurityTokenValidationException("Token scope claims are incomplete: missing scope_version");
            }

            if (!_allowLegacyTokens)
            {
                throw new SecurityTokenValidationException("Legacy JWT tokens without scope_version are not allowed");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new SecurityTokenValidationException("Token scope claims are incomplete: missing tenant_id");
        }

        if (allowedDatabases.Count == 0)
        {
            throw new SecurityTokenValidationException("Token scope claims are incomplete: missing allowed_databases");
        }
    }
}
/// <summary>
/// Tenant scope contract embedded in JWT claims.
/// </summary>
public sealed record JwtTenantScope(
    string TenantId,
    IReadOnlyList<string> AllowedDatabases,
    DatabasePermission Permissions,
    string ScopeVersion = TenantAwareClaims.CurrentScopeVersion)
{
    /// <summary>
    /// Creates a normalized tenant scope object for JWT claim generation.
    /// </summary>
    public static JwtTenantScope Create(
        string tenantId,
        DatabasePermission permissions,
        params string[] allowedDatabases)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var normalizedDatabases = allowedDatabases
            .Where(static db => !string.IsNullOrWhiteSpace(db))
            .Select(static db => db.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedDatabases.Length == 0)
        {
            throw new ArgumentException("At least one allowed database is required", nameof(allowedDatabases));
        }

        return new JwtTenantScope(tenantId, normalizedDatabases, permissions);
    }
}
