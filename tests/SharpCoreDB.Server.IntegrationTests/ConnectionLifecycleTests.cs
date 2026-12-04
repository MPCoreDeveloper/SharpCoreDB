// <copyright file="ConnectionLifecycleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;
using DatabaseRole = SharpCoreDB.Server.Core.DatabaseRole;
// Aliased rather than `using SharpCoreDB.Server.Core;`: that namespace also declares HealthStatus, which
// would collide with SharpCoreDB.Server.Protocol.HealthStatus used below.
using ProductVersion = SharpCoreDB.Server.Core.ProductVersion;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Tests for session/connection lifecycle: connect, ping, disconnect.
/// Validates the gRPC service layer handles sessions correctly.
/// </summary>
public sealed class ConnectionLifecycleTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task Connect_WithValidDatabase_ReturnsSuccess()
    {
        // Arrange
        var request = new ConnectRequest
        {
            DatabaseName = "testdb",
            UserName = "admin",
            Password = "admin123",
            ClientName = "IntegrationTest",
            ClientVersion = "1.0.0",
        };

        // Act
        var response = await _service.Connect(request, TestServerCallContext.Create());

        // Assert
        Assert.Equal(ConnectionStatus.Success, response.Status);
        Assert.False(string.IsNullOrWhiteSpace(response.SessionId));
        // Derived, not the "1.5.0" literal this used to pin (see Connect_ReportsTheAssemblyProductVersion).
        Assert.Equal(ProductVersion.Current, response.ServerVersion);
    }

    [Fact]
    public async Task Connect_ReturnsAccessToken_BoundToTheCreatedSession()
    {
        // Issue #550: Connect authenticated the user, minted a JWT and then threw it away, so a client that
        // had connected correctly was rejected on its very next call — it had nothing to present. The token
        // has to reach the caller, and its session claim has to name the session the caller was given.
        var response = await _service.Connect(new ConnectRequest
        {
            DatabaseName = "testdb",
            UserName = "admin",
            Password = "admin123",
            ClientName = "IntegrationTest",
            ClientVersion = "1.0.0",
        }, TestServerCallContext.Create());

        Assert.Equal(ConnectionStatus.Success, response.Status);
        Assert.False(string.IsNullOrWhiteSpace(response.AccessToken));

        var tokenService = _fixture.TokenService!;
        var principal = tokenService.ValidateToken(response.AccessToken);

        Assert.Equal(response.SessionId, tokenService.GetSessionIdFromToken(principal));
        Assert.Equal("admin", tokenService.GetUsernameFromToken(principal));
        Assert.Equal(DatabaseRole.Admin, RbacService.GetRoleFromPrincipal(principal));
    }

    [Fact]
    public async Task Connect_WithEmptyPassword_ReturnsInvalidCredentials_NotServerUnavailable()
    {
        // A missing credential is a rejected login. Authenticate throws on empty input and the catch-all in
        // Connect turned that into ServerUnavailable, which is not an error any client can act on.
        var response = await _service.Connect(new ConnectRequest
        {
            DatabaseName = "testdb",
            UserName = "admin",
            Password = string.Empty,
        }, TestServerCallContext.Create());

        Assert.Equal(ConnectionStatus.InvalidCredentials, response.Status);
    }

    [Fact]
    public async Task Connect_ReportsTheAssemblyProductVersion()
    {
        // Arrange — the handshake answered ServerVersion = "1.5.0" on a 2.3.1 build, so any client that shows
        // the negotiated server version (SCDMS does) displayed a release many minors old. ProductVersion is
        // the single resolver behind this field, the REST root document, the detailed health payload and the
        // PostgreSQL-wire version() string.
        var request = new ConnectRequest
        {
            DatabaseName = "testdb",
            UserName = "admin",
            Password = "admin123",
            ClientName = "IntegrationTest",
            ClientVersion = "1.0.0",
        };
        var assemblyVersion = typeof(ProductVersion).Assembly.GetName().Version!.ToString(3);

        // Act
        var response = await _service.Connect(request, TestServerCallContext.Create());

        // Assert
        Assert.Equal(ConnectionStatus.Success, response.Status);
        Assert.Equal(ProductVersion.Current, response.ServerVersion);
        Assert.Equal(assemblyVersion, response.ServerVersion);
        Assert.NotEqual("1.5.0", response.ServerVersion);
    }

    [Fact]
    public async Task Connect_WithEmptyDatabase_DefaultsToMaster()
    {
        // Arrange
        var request = new ConnectRequest
        {
            DatabaseName = "",
            UserName = "admin",
            Password = "admin123",
            ClientName = "IntegrationTest",
        };

        // Act
        var response = await _service.Connect(request, TestServerCallContext.Create());

        // Assert
        Assert.Equal(ConnectionStatus.Success, response.Status);
        Assert.False(string.IsNullOrWhiteSpace(response.SessionId));
    }

    [Fact]
    public async Task Connect_WithNonexistentDatabase_ReturnsDatabaseNotFound()
    {
        // Arrange
        var request = new ConnectRequest
        {
            DatabaseName = "nonexistent_db",
            UserName = "admin",
            Password = "admin123",
        };

        // Act
        var response = await _service.Connect(request, TestServerCallContext.Create());

        // Assert
        Assert.Equal(ConnectionStatus.DatabaseNotFound, response.Status);
    }

    [Fact]
    public async Task Disconnect_WithValidSession_Succeeds()
    {
        // Arrange — create session first
        var connectResponse = await _service.Connect(new ConnectRequest
        {
            DatabaseName = "testdb",
            UserName = "admin",
            Password = "admin123",
            ClientName = "IntegrationTest",
        }, TestServerCallContext.Create());

        // Act
        var disconnectResponse = await _service.Disconnect(new DisconnectRequest
        {
            SessionId = connectResponse.SessionId,
        }, TestServerCallContext.Create());

        // Assert
        Assert.True(disconnectResponse.Success);
    }

    [Fact]
    public async Task Ping_ReturnsServerTimeAndConnectionCount()
    {
        // Act
        var response = await _service.Ping(new PingRequest(), TestServerCallContext.Create());

        // Assert
        Assert.True(response.ServerTime > 0);
        Assert.True(response.ActiveConnections >= 0);
    }

    [Fact]
    public async Task HealthCheck_ReturnsHealthy()
    {
        // Act
        var response = await _service.HealthCheck(
            new HealthCheckRequest(), TestServerCallContext.Create());

        // Assert
        Assert.Equal(HealthStatus.Healthy, response.Status);
        Assert.Contains("healthy", response.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Connect_MultipleClients_EachGetsUniqueSession()
    {
        // Arrange & Act
        var sessions = new HashSet<string>();
        for (var i = 0; i < 5; i++)
        {
            var response = await _service.Connect(new ConnectRequest
            {
                DatabaseName = "testdb",
                UserName = "admin",
                Password = "admin123",
                ClientName = $"IntegrationTest-{i}",
            }, TestServerCallContext.Create());

            Assert.Equal(ConnectionStatus.Success, response.Status);
            sessions.Add(response.SessionId);
        }

        // Assert — all session IDs are unique
        Assert.Equal(5, sessions.Count);
    }
}
