// <copyright file="SecurityHardeningTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Hardening cases for authentication abuse and request-size guards.
/// </summary>
/// <remarks>
/// Before this suite the server rate-limited requests per client IP and nothing else: a slow or distributed
/// password guess against one account stayed under that limit indefinitely, an empty statement on
/// <c>POST /api/v1/execute</c> and on the gRPC <c>ExecuteNonQuery</c> reached the engine and surfaced as an
/// internal error, and a multi-megabyte statement was buffered, parsed and planned. These cases pin the
/// per-principal lockout (<see cref="FailedLoginThrottle"/>), the shared size limits
/// (<see cref="RequestLimits"/>) and the constant-time hash comparison.
/// </remarks>
public sealed class SecurityHardeningTests(TestServerFixture fixture) : IClassFixture<TestServerFixture>
{
    private readonly TestServerFixture _fixture = fixture;

    // ── Per-principal lockout (FailedLoginThrottle) ──

    [Fact]
    public void Authenticate_RepeatedFailures_LockThePrincipalOut()
    {
        // Arrange
        var authService = CreateAuthService();

        // Act — exactly the configured number of failures, then one attempt with the *correct* password.
        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures; attempt++)
        {
            var failure = authService.Authenticate("admin", "wrong-password", $"session-{attempt}");
            Assert.False(failure.IsAuthenticated);
            Assert.False(failure.IsThrottled);
        }

        var locked = authService.Authenticate("admin", "admin123", "session-locked");

        // Assert — a guesser must not be able to buy a correct attempt by burning the counter, and a client
        // that is refused learns how long to wait.
        Assert.False(locked.IsAuthenticated);
        Assert.True(locked.IsThrottled);
        Assert.InRange(locked.RetryAfterSeconds, 1, (int)FailedLoginThrottle.DefaultLockout.TotalSeconds);
    }

    [Fact]
    public void Authenticate_AfterTheLockoutWindow_AllowsAgain()
    {
        // Arrange
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
        var authService = CreateAuthService(new FailedLoginThrottle(clock));

        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures; attempt++)
        {
            authService.Authenticate("admin", "wrong-password", $"session-{attempt}");
        }

        Assert.True(authService.Authenticate("admin", "admin123", "session-1").IsThrottled);

        // Act — the lockout is temporary, not a permanent ban.
        clock.Advance(FailedLoginThrottle.DefaultLockout + TimeSpan.FromSeconds(1));
        var afterLockout = authService.Authenticate("admin", "admin123", "session-2");

        // Assert
        Assert.True(afterLockout.IsAuthenticated);
        Assert.False(afterLockout.IsThrottled);
    }

    [Fact]
    public void Authenticate_FailuresForOneUser_DoNotLockAnotherOut()
    {
        // Arrange
        var authService = CreateAuthService();

        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures; attempt++)
        {
            authService.Authenticate("admin", "wrong-password", $"session-{attempt}");
        }

        // Act
        var writer = authService.Authenticate("writer", "writer123", "session-writer");

        // Assert — the throttle is per principal, so one targeted account cannot deny service to the rest.
        Assert.True(writer.IsAuthenticated);
    }

    [Fact]
    public void Authenticate_SuccessInBetween_ResetsTheFailureCounter()
    {
        // Arrange
        var authService = CreateAuthService();

        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures - 1; attempt++)
        {
            authService.Authenticate("admin", "wrong-password", $"session-{attempt}");
        }

        // Act — a legitimate sign-in clears the history, then the user mistypes again.
        Assert.True(authService.Authenticate("admin", "admin123", "session-ok").IsAuthenticated);
        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures - 1; attempt++)
        {
            authService.Authenticate("admin", "wrong-password", $"session-after-{attempt}");
        }

        // Assert
        Assert.True(authService.Authenticate("admin", "admin123", "session-ok-again").IsAuthenticated);
    }

    [Fact]
    public void Authenticate_PasswordDifferingInLastCharacter_Fails()
    {
        // Arrange — the constant-time comparison must still reject a near miss.
        var authService = CreateAuthService();

        // Act
        var result = authService.Authenticate("admin", "admin124", "session-near-miss");

        // Assert
        Assert.False(result.IsAuthenticated);
        Assert.Equal("Invalid username or password", result.ErrorMessage);
    }

    [Fact]
    public void AuthenticateForBinaryProtocolScram_RepeatedFailures_LockThePrincipalOut()
    {
        // Arrange
        var authService = CreateAuthService();

        // Act — SCRAM proof failures go through the same per-principal throttle as password logins.
        for (var attempt = 0; attempt < FailedLoginThrottle.DefaultMaxFailures; attempt++)
        {
            var failure = authService.AuthenticateForBinaryProtocolScram("admin", proofVerified: false);
            Assert.False(failure.IsAuthenticated);
            Assert.False(failure.IsThrottled);
        }

        var locked = authService.AuthenticateForBinaryProtocolScram("admin", proofVerified: true);

        // Assert
        Assert.False(locked.IsAuthenticated);
        Assert.True(locked.IsThrottled);
    }

    [Fact]
    public void AuthenticateForBinaryProtocolScram_ValidProof_ReturnsConfiguredRole()
    {
        var authService = CreateAuthService();

        var result = authService.AuthenticateForBinaryProtocolScram("admin", proofVerified: true);

        Assert.True(result.IsAuthenticated);
        Assert.Equal(DatabaseRole.Admin, result.Role);
    }

    [Fact]
    public void Authenticate_UppercaseConfiguredHash_StillAuthenticates()
    {
        // Arrange — hex case is folded before the fixed-time comparison, so an existing configuration that
        // stored an upper-case hash keeps working.
        var authService = CreateAuthService(configuration: CreateTestConfig(uppercaseAdminHash: true));

        // Act
        var result = authService.Authenticate("admin", "admin123", "session-upper");

        // Assert
        Assert.True(result.IsAuthenticated);
    }

    // ── Configuration binding of the tenant scope (fails open before the fix) ──

    [Fact]
    public void ConfigurationBinding_ConfiguredAllowedDatabases_IsAuthoritative()
    {
        // Arrange — the configuration binder adds to the list instance a property is initialized with.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:Security:Users:0:Username"] = "reader",
                ["Server:Security:Users:0:PasswordHash"] = "unused",
                ["Server:Security:Users:0:Role"] = "reader",
                ["Server:Security:Users:0:AllowedDatabases:0"] = "master",
            })
            .Build();

        // Act
        var config = configuration.GetSection("Server").Get<ServerConfiguration>();

        // Assert — with a ["*"] default this produced ["*", "master"], so a scoped user silently became a
        // wildcard user and could read every other database.
        var user = Assert.Single(config!.Security.Users);
        Assert.Equal(["master"], user.AllowedDatabases);
    }

    [Fact]
    public void Authenticate_UserScopedToOneDatabase_TokenDoesNotGrantAnother()
    {
        // Arrange
        var authService = CreateAuthService(configuration: CreateTestConfig(readerDatabases: ["master"]));

        // Act
        var result = authService.Authenticate("writer", "writer123", "session-scope");

        // Assert
        Assert.True(result.IsAuthenticated);
        var principal = new JwtTokenService("integration-test-secret-key-32chars!!", 1)
            .ValidateToken(result.Token!);

        Assert.True(principal.HasDatabaseAccess("master"));
        Assert.False(principal.HasDatabaseAccess("other"));
    }

    // ── Request-size guards (RequestLimits) ──

    [Fact]
    public void StatementLength_AtTheLimit_IsAllowed_PastIt_IsRefused()
    {
        Assert.True(RequestLimits.IsStatementLengthAllowed(new string('a', RequestLimits.MaxStatementLength)));
        Assert.False(RequestLimits.IsStatementLengthAllowed(new string('a', RequestLimits.MaxStatementLength + 1)));
        Assert.True(RequestLimits.IsStatementLengthAllowed(null));
    }

    [Fact]
    public void Batch_TooManyStatements_IsRefused()
    {
        var tooMany = Enumerable.Repeat("SELECT 1", RequestLimits.MaxBatchStatements + 1).ToArray();

        Assert.True(RequestLimits.IsBatchAllowed(["SELECT 1", "SELECT 2"]));
        Assert.False(RequestLimits.IsBatchAllowed(tooMany));
        Assert.False(RequestLimits.IsBatchAllowed(null));
    }

    // ── gRPC guards (DatabaseService) ──

    [Fact]
    public async Task ExecuteNonQuery_EmptyStatement_IsInvalidArgumentNotInternal()
    {
        // Arrange
        var service = _fixture.CreateDatabaseService();

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => service.ExecuteNonQuery(
            new NonQueryRequest { SessionId = _fixture.TestSessionId!, Sql = "   " },
            TestServerCallContext.Create()));

        // Assert — a client mistake is the client's error, not a 500-class internal failure.
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task ExecuteQuery_OversizedStatement_IsRejectedBeforeParsing()
    {
        // Arrange
        var service = _fixture.CreateDatabaseService();
        var request = new QueryRequest
        {
            SessionId = _fixture.TestSessionId!,
            Sql = "SELECT * FROM users WHERE name = '" + new string('x', RequestLimits.MaxStatementLength) + "'",
        };

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => service.ExecuteQuery(
            request,
            new TestServerStreamWriter<QueryResponse>(),
            TestServerCallContext.Create()));

        // Assert
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Contains(RequestLimits.MaxStatementLength.ToString(), error.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteNonQuery_OversizedStatement_IsRejectedBeforeParsing()
    {
        // Arrange
        var service = _fixture.CreateDatabaseService();
        var request = new NonQueryRequest
        {
            SessionId = _fixture.TestSessionId!,
            Sql = "INSERT INTO users (name) VALUES ('" + new string('x', RequestLimits.MaxStatementLength) + "')",
        };

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => service.ExecuteNonQuery(
            request,
            TestServerCallContext.Create()));

        // Assert
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    // ── Anonymous health payload ──

    [Fact]
    public void DetailedHealth_OnAHealthyServer_ReportsNoDatabaseErrors()
    {
        // Arrange & Act
        var health = _fixture.GetHealthCheckService().GetDetailedHealth();

        // Assert — the anonymous diagnostic payload keeps its documented shape, and a database that cannot be
        // opened contributes a stable reason rather than the exception text (see HealthCheckService).
        Assert.Empty(health.DatabaseErrors);
        Assert.Equal("healthy", health.Checks["databases"]);
        Assert.True(health.DatabasesOnline > 0);
    }

    // ── Helpers ──

    private static UserAuthenticationService CreateAuthService(
        FailedLoginThrottle? throttle = null,
        ServerConfiguration? configuration = null)
    {
        var config = configuration ?? CreateTestConfig();
        var tokenService = new JwtTokenService("integration-test-secret-key-32chars!!", 1);
        var auditService = new TenantSecurityAuditService(
            new TenantSecurityAuditStore(),
            NullLogger<TenantSecurityAuditService>.Instance);

        return new UserAuthenticationService(
            Options.Create(config),
            tokenService,
            auditService,
            NullLogger<UserAuthenticationService>.Instance,
            throttle);
    }

    private static ServerConfiguration CreateTestConfig(bool uppercaseAdminHash = false, string[]? readerDatabases = null)
    {
        const string adminHash = "240be518fabd2724ddb6f04eeb1da5967448d7e831c08c8fa822809f74c720a9"; // SHA-256 of "admin123"

        return new ServerConfiguration
        {
            ServerName = "SecurityHardening",
            BindAddress = "127.0.0.1",
            GrpcPort = 0,
            DefaultDatabase = "testdb",
            Databases = [new DatabaseInstanceConfiguration { Name = "testdb", DatabasePath = "test.db" }],
            Security = new SecurityConfiguration
            {
                TlsCertificatePath = "dummy.pem",
                TlsPrivateKeyPath = "dummy.key",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
                Users =
                [
                    new UserConfiguration
                    {
                        Username = "admin",
                        PasswordHash = uppercaseAdminHash ? adminHash.ToUpperInvariant() : adminHash,
                        Role = "admin",
                    },
                    // SHA-256 of "writer123"
                    new UserConfiguration
                    {
                        Username = "writer",
                        PasswordHash = "0a42b8f38c2c1b24ac890f9f72abb8a186160e9a7e909237a84734660154487b",
                        Role = "writer",
                        AllowedDatabases = readerDatabases is null ? [] : [.. readerDatabases],
                    },
                ],
            },
        };
    }

    /// <summary>
    /// A clock the test advances by hand, so lockout expiry is asserted without sleeping.
    /// </summary>
    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
