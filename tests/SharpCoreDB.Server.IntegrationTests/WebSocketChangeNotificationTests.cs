// <copyright file="WebSocketChangeNotificationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.WebSockets;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;
using WsMessageType = SharpCoreDB.Server.Core.WebSockets.WebSocketMessageType;
using WireMessageType = System.Net.WebSockets.WebSocketMessageType;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// HTTPS WebSocket delivery tests for the optional change notification service (feature 023, issue #1240).
/// The handler itself only runs on the HTTPS API endpoint; the in-process pairs exercise its protocol handling.
/// </summary>
public sealed class WebSocketChangeNotificationTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new() { EnableNotifications = true };
    private CoreDatabaseService _service = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, name TEXT)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task SubscribeOverWebSocket_Insert_ReceivesPushedNotification()
    {
        await using var handler = CreateHandler();
        var (client, server) = InProcessWebSocket.CreatePair();
        var handlerTask = handler.HandleAsync(server, Token);

        var token = _fixture.TokenService!.GenerateToken("test-user", "ws-change-1", "admin");
        await SendJsonAsync(client, new WebSocketRequest
        {
            Type = WsMessageType.Auth,
            Id = "auth",
            Token = token,
            Database = "testdb",
        });
        var auth = await ReceiveJsonAsync(client);
        Assert.True(auth.Success, auth.Error);

        await SendJsonAsync(client, new WebSocketRequest
        {
            Type = WsMessageType.Subscribe,
            Id = "sub",
            Table = "t",
        });
        var ack = await ReceiveJsonAsync(client);
        Assert.Equal(WsMessageType.Ack, ack.Type);
        Assert.True(ack.Success, ack.Error);
        Assert.False(string.IsNullOrWhiteSpace(ack.SubscriptionId));

        await _service.ExecuteNonQuery(new NonQueryRequest
        {
            SessionId = _fixture.TestSessionId!,
            Sql = "INSERT INTO t (id, a, name) VALUES (5, 1, 'ws')",
        }, TestServerCallContext.Create(Token));

        WebSocketResponse? notification = null;
        for (var i = 0; i < 50 && notification is null; i++)
        {
            var frame = await ReceiveJsonAsync(client);
            if (frame.Type == WsMessageType.Notification && frame.Operation == "Insert")
            {
                notification = frame;
            }
        }

        Assert.NotNull(notification);
        Assert.Equal("t", notification!.Table);
        Assert.Equal("5", notification.PrimaryKey);
        Assert.Equal("ws", notification.NewValues?["name"]);

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", Token);
        await handlerTask;
    }

    private WebSocketHandler CreateHandler()
    {
        return new WebSocketHandler(
            _fixture.DatabaseRegistry!,
            _fixture.SessionManager!,
            _fixture.TokenService!,
            new RbacService(NullLogger<RbacService>.Instance),
            Options.Create(new ServerConfiguration
            {
                ServerName = "Test",
                BindAddress = "127.0.0.1",
                GrpcPort = 0,
                DefaultDatabase = "testdb",
                Databases = [],
                Security = new SecurityConfiguration
                {
                    TlsCertificatePath = "dummy.pem",
                    TlsPrivateKeyPath = "dummy.key",
                    JwtSecretKey = "integration-test-secret-key-32chars!!",
                },
                WebSocketMaxMessageSize = 1024 * 1024,
                WebSocketKeepAliveSeconds = 30,
            }),
            NullLogger<WebSocketHandler>.Instance);
    }

    private static async Task SendJsonAsync(WebSocket socket, WebSocketRequest request)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, WebSocketJsonOptions.Default);
        await socket.SendAsync(bytes.AsMemory(), WireMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<WebSocketResponse> ReceiveJsonAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
        Assert.Equal(WireMessageType.Text, result.MessageType);
        var response = JsonSerializer.Deserialize<WebSocketResponse>(buffer.AsSpan(0, result.Count), WebSocketJsonOptions.Default);
        Assert.NotNull(response);
        return response!;
    }
}
