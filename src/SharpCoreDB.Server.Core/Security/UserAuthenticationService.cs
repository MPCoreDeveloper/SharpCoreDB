// <copyright file="UserAuthenticationService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core.Observability;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace SharpCoreDB.Server.Core.Security;

public sealed class UserAuthenticationService(
    IOptions<ServerConfiguration> configuration,
    JwtTokenService tokenService,
    TenantSecurityAuditService securityAuditService,
    ILogger<UserAuthenticationService> logger,
    FailedLoginThrottle? failedLoginThrottle = null)
{
    private readonly ServerConfiguration _config = configuration.Value;
    private readonly JwtTokenService _tokenService = tokenService;
    private readonly TenantSecurityAuditService _securityAuditService = securityAuditService;
    private readonly ILogger<UserAuthenticationService> _logger = logger;
    private readonly FailedLoginThrottle _failedLoginThrottle = failedLoginThrottle ?? new FailedLoginThrottle();

    /// <summary>
    /// Authenticates a user and returns a result with JWT token and role.
    /// </summary>
    /// <param name="username">Login username.</param>
    /// <param name="password">Plaintext password.</param>
    /// <param name="sessionId">Session identifier to embed in the token.</param>
    /// <returns>Authentication result.</returns>
    public AuthenticationResult Authenticate(string username, string password, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        return AuthenticateCore(
            username,
            user => ConfiguredUserPasswordHasher.Verify(password, user.PasswordHash),
            sessionId,
            protocol: "Auth",
            credentialFailureReason: "Password hash mismatch");
    }

    /// <summary>
    /// Authenticates a PostgreSQL-wire client without issuing a JWT. The binary protocol uses the same
    /// configured-user hashes, per-principal lockout, and security audit trail as the other login paths.
    /// </summary>
    /// <param name="username">Configured username supplied in the startup message.</param>
    /// <param name="password">Password supplied in the PasswordMessage over TLS.</param>
    /// <returns>Authentication result with the configured role when successful.</returns>
    public AuthenticationResult AuthenticateForBinaryProtocol(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return AuthenticationResult.Failed("Invalid username or password");
        }

        return AuthenticateCore(
            username,
            user => ConfiguredUserPasswordHasher.Verify(password, user.PasswordHash),
            sessionId: null,
            protocol: "Binary",
            credentialFailureReason: "Password hash mismatch");
    }

    /// <summary>
    /// Gets whether the wire listener may use the legacy cleartext password challenge inside TLS when a user has
    /// no SCRAM-SHA-256 verifier. SCRAM is the only offered method unless this is explicitly enabled.
    /// </summary>
    public bool AllowCleartextPasswordFallback => _config.Security.AllowCleartextPasswordFallback;

    /// <summary>
    /// Gets the SCRAM-SHA-256 verifier material for a configured user, if the account can authenticate with SCRAM.
    /// </summary>
    /// <param name="username">Configured username supplied in the startup message.</param>
    /// <returns>The verifier material, or <see langword="null"/> for unknown users or legacy-only accounts.</returns>
    public ScramSha256Credential? GetScramCredential(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var user = _config.Security.Users
            .FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
        return user is not null && ConfiguredUserPasswordHasher.TryGetScramCredential(user, out var credential)
            ? credential
            : null;
    }

    /// <summary>
    /// Completes a PostgreSQL-wire SCRAM authentication attempt using the outcome of the server proof check.
    /// Applies the same throttle, lockout, audit, role and tenant logic as the other login paths.
    /// </summary>
    /// <param name="username">Configured username supplied in the startup message.</param>
    /// <param name="proofVerified">Whether the SCRAM client proof matched the configured verifier.</param>
    /// <returns>Authentication result with the configured role when successful.</returns>
    public AuthenticationResult AuthenticateForBinaryProtocolScram(string username, bool proofVerified)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return AuthenticationResult.Failed("Invalid username or password");
        }

        return AuthenticateCore(
            username,
            _ => proofVerified,
            sessionId: null,
            protocol: "Binary",
            credentialFailureReason: "SCRAM proof mismatch");
    }

    private AuthenticationResult AuthenticateCore(
        string username,
        Func<UserConfiguration, bool> verifyCredentials,
        string? sessionId,
        string protocol,
        string credentialFailureReason)
    {
        // Hardening: per-principal lockout. The IP rate limiter bounds request volume but not a slow,
        // distributed guess against one account, so a locked principal is refused before any hashing.
        var throttleDecision = _failedLoginThrottle.Evaluate(username);
        if (!throttleDecision.IsAllowed)
        {
            // The principal is not written to the log line: it is user input and a line break in it forges log
            // entries (CodeQL "Log entries created from user input"). The audit event below carries the principal,
            // which is where an operator looks for it.
            _logger.LogWarning(
                "Authentication refused: principal is locked out after repeated failures, retry after {RetryAfterSeconds}s",
                throttleDecision.RetryAfterSeconds);

            EmitLoginEvent(
                eventType: TenantSecurityEventType.LoginFailed,
                tenantId: "unknown",
                principal: username,
                isAllowed: false,
                code: "LOGIN_THROTTLED",
                reason: $"Too many failed attempts; retry after {throttleDecision.RetryAfterSeconds} seconds",
                protocol);

            return AuthenticationResult.Throttled(throttleDecision.RetryAfterSeconds);
        }

        var user = _config.Security.Users
            .FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

        if (user is null)
        {
            _failedLoginThrottle.RecordFailure(username);
            _logger.LogWarning("Authentication failed: user '{Username}' not found", LogText.OneLine(username));
            EmitLoginEvent(
                eventType: TenantSecurityEventType.LoginFailed,
                tenantId: "unknown",
                principal: username,
                isAllowed: false,
                code: "LOGIN_USER_NOT_FOUND",
                reason: "User not found",
                protocol);

            return AuthenticationResult.Failed("Invalid username or password");
        }

        if (!verifyCredentials(user))
        {
            _failedLoginThrottle.RecordFailure(username);
            _logger.LogWarning("Authentication failed: invalid credentials for user '{Username}'", LogText.OneLine(username));
            EmitLoginEvent(
                eventType: TenantSecurityEventType.LoginFailed,
                tenantId: string.IsNullOrWhiteSpace(user.TenantId) ? "default" : user.TenantId,
                principal: username,
                isAllowed: false,
                code: "LOGIN_INVALID_PASSWORD",
                reason: credentialFailureReason,
                protocol);

            return AuthenticationResult.Failed("Invalid username or password");
        }

        var role = ParseRole(user.Role);
        var tenantScope = BuildTenantScope(user, role);
        var token = sessionId is null
            ? null
            : _tokenService.GenerateToken(username, sessionId, user.Role, tenantScope);

        // A successful sign-in clears the failure history so a legitimate user who mistyped a few times
        // is not locked out later in the same window.
        _failedLoginThrottle.RecordSuccess(username);

        _logger.LogInformation(
            "User '{Username}' authenticated successfully with role '{Role}' and tenant '{TenantId}' scope",
            LogText.OneLine(username), role, LogText.OneLine(tenantScope.TenantId));

        EmitLoginEvent(
            eventType: TenantSecurityEventType.LoginSucceeded,
            tenantId: tenantScope.TenantId,
            principal: username,
            isAllowed: true,
            code: "LOGIN_OK",
            reason: "Authentication succeeded",
            protocol);

        return token is null
            ? AuthenticationResult.Succeeded(role)
            : AuthenticationResult.Succeeded(token, role);
    }

    /// <summary>
    /// Creates a tenant-aware claims principal for a configured user.
    /// Intended for non-JWT protocol paths that still require equivalent policy evaluation.
    /// </summary>
    /// <param name="username">Configured username.</param>
    /// <returns>Claims principal for the configured user or <see langword="null"/> if user does not exist.</returns>
    public ClaimsPrincipal? CreatePrincipalForUser(string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var user = _config.Security.Users
            .FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

        if (user is null)
        {
            return null;
        }

        var role = ParseRole(user.Role);
        var tenantScope = BuildTenantScope(user, role);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Username),
            new(ClaimTypes.Role, user.Role),
        };

        claims.AddRange(TenantAwareTokenService
            .CreateClaimsBuilder()
            .WithTenantId(tenantScope.TenantId)
            .WithAllowedDatabases([..tenantScope.AllowedDatabases])
            .WithDatabasePermissions(tenantScope.Permissions)
            .WithScopeVersion(tenantScope.ScopeVersion)
            .Build());

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "ConfigurationUser"));
    }

    /// <summary>
    /// Validates that a user exists and returns their configured role.
    /// Does not verify password — use for session lookups where JWT is already validated.
    /// </summary>
    /// <param name="username">Login username.</param>
    /// <returns>The user's role, or null if user not found.</returns>
    public DatabaseRole? GetUserRole(string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var user = _config.Security.Users
            .FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

        return user is null ? null : ParseRole(user.Role);
    }

    /// <summary>
    /// Gets the configured tenant identifier for a user.
    /// </summary>
    /// <param name="username">Login username.</param>
    /// <returns>Tenant identifier or <see langword="null"/> when user is not found.</returns>
    public string? GetUserTenantId(string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var user = _config.Security.Users
            .FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

        if (user is null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(user.TenantId)
            ? "default"
            : user.TenantId.Trim();
    }

    private static JwtTenantScope BuildTenantScope(UserConfiguration user, DatabaseRole role)
    {
        ArgumentNullException.ThrowIfNull(user);

        var tenantId = string.IsNullOrWhiteSpace(user.TenantId)
            ? "default"
            : user.TenantId.Trim();

        var allowedDatabases = user.AllowedDatabases
            .Where(static db => !string.IsNullOrWhiteSpace(db))
            .Select(static db => db.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (allowedDatabases.Length == 0)
        {
            allowedDatabases = ["*"];
        }

        var scopeVersion = string.IsNullOrWhiteSpace(user.ScopeVersion)
            ? TenantAwareClaims.CurrentScopeVersion
            : user.ScopeVersion.Trim();

        return new JwtTenantScope(tenantId, allowedDatabases, MapRoleToDatabasePermission(role), scopeVersion);
    }

    private static DatabasePermission MapRoleToDatabasePermission(DatabaseRole role) => role switch
    {
        DatabaseRole.Admin => DatabasePermission.All,
        DatabaseRole.Writer => DatabasePermission.Connect
            | DatabasePermission.Select
            | DatabasePermission.Insert
            | DatabasePermission.Update
            | DatabasePermission.Delete
            | DatabasePermission.Execute,
        _ => DatabasePermission.Connect | DatabasePermission.Select,
    };

    private static DatabaseRole ParseRole(string role) => role.ToLowerInvariant() switch
    {
        "admin" => DatabaseRole.Admin,
        "writer" => DatabaseRole.Writer,
        "reader" => DatabaseRole.Reader,
        _ => DatabaseRole.Reader,
    };

    private void EmitLoginEvent(
        TenantSecurityEventType eventType,
        string tenantId,
        string principal,
        bool isAllowed,
        string code,
        string reason,
        string protocol)
    {
        _securityAuditService.Emit(new TenantSecurityAuditEvent(
            TimestampUtc: DateTime.UtcNow,
            EventType: eventType,
            TenantId: string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId,
            DatabaseName: "n/a",
            Principal: principal,
            Protocol: protocol,
            IsAllowed: isAllowed,
            DecisionCode: code,
            Reason: reason));
    }
}

/// <summary>
/// Result of a user authentication attempt.
/// </summary>
public sealed class AuthenticationResult
{
    /// <summary>Whether authentication succeeded.</summary>
    public bool IsAuthenticated { get; private init; }

    /// <summary>JWT token (only set on success).</summary>
    public string? Token { get; private init; }

    /// <summary>Authenticated user's role (only set on success).</summary>
    public DatabaseRole Role { get; private init; }

    /// <summary>Error message (only set on failure).</summary>
    public string? ErrorMessage { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the attempt was refused because the principal is locked out after
    /// repeated failures (<see cref="FailedLoginThrottle"/>).
    /// </summary>
    public bool IsThrottled { get; private init; }

    /// <summary>Gets the seconds the caller has to wait before another attempt is accepted.</summary>
    public int RetryAfterSeconds { get; private init; }

    /// <summary>Creates a successful authentication result.</summary>
    public static AuthenticationResult Succeeded(string token, DatabaseRole role) => new()
    {
        IsAuthenticated = true,
        Token = token,
        Role = role,
    };

    /// <summary>Creates a successful authentication result for a protocol that does not issue a JWT.</summary>
    public static AuthenticationResult Succeeded(DatabaseRole role) => new()
    {
        IsAuthenticated = true,
        Role = role,
    };

    /// <summary>Creates a failed authentication result.</summary>
    public static AuthenticationResult Failed(string errorMessage) => new()
    {
        IsAuthenticated = false,
        ErrorMessage = errorMessage,
    };

    /// <summary>
    /// Creates a result for a principal that is temporarily locked out after repeated failed attempts.
    /// </summary>
    /// <param name="retryAfterSeconds">Seconds until the next attempt is accepted.</param>
    public static AuthenticationResult Throttled(int retryAfterSeconds) => new()
    {
        IsAuthenticated = false,
        IsThrottled = true,
        RetryAfterSeconds = retryAfterSeconds,
        ErrorMessage = "Too many failed attempts; try again later",
    };
}
