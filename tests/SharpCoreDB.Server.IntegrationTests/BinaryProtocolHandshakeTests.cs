// <copyright file="BinaryProtocolHandshakeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// End-to-end protocol handshake tests for the PostgreSQL-compatible binary listener.
/// Validates TLS-only startup, password authentication, parameter status reporting, and deterministic auth failures.
/// </summary>
public sealed class BinaryProtocolHandshakeTests : IAsyncLifetime
{
    private const int ProtocolVersion3 = 196608;

    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync()
        => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync()
        => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleConnectionAsync_WithSslRequestFollowedByStartup_ShouldContinueHandshake()
    {
        // Arrange / Act: ConverseAsync negotiates SSLRequest -> S, completes TLS, then StartAsync
        // supplies the startup message and answers the password challenge.
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
            await StartAsync(stream, cancellationToken));

        // Assert
        var authenticationOk = Assert.Single(messages.Where(static message => message.Type == (byte)'R'));
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(authenticationOk.Payload));
        Assert.Contains(messages, static message => message.Type == (byte)'K');
        Assert.Equal((byte)'Z', messages[^1].Type);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithPbkdf2PasswordHash_ShouldAuthenticateWithDerivedScramKeys()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
            await StartAsync(stream, cancellationToken, user: "writer", password: "writer123"));

        var authenticationOk = Assert.Single(messages.Where(static message => message.Type == (byte)'R'));
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(authenticationOk.Payload));
        Assert.Equal((byte)'Z', messages[^1].Type);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithStartupWithoutPassword_ShouldChallengeWithScram()
    {
        // Arrange / Act: a startup message must not authenticate on its own; the first response is AuthenticationSASL.
        var challenge = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
            await RequestAuthenticationAsync(stream, "admin", "testdb", cancellationToken));

        // Assert
        Assert.Equal((byte)'R', challenge.Type);
        Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(challenge.Payload)); // AuthenticationSASL
        var mechanisms = Encoding.ASCII.GetString(challenge.Payload, 4, challenge.Payload.Length - 4)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["SCRAM-SHA-256"], mechanisms);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithOversizedSaslMessage_ShouldRejectBeforeReadingPayload()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var challenge = await RequestAuthenticationAsync(stream, "admin", "testdb", cancellationToken);
            Assert.Equal((byte)'R', challenge.Type);
            Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(challenge.Payload));
            Assert.False(_fixture.AllowCleartextPasswordFallback);

            // Declare a 5000-byte payload (above the 4096-byte SASL bound) but send no payload bytes.
            var oversizedHeader = new byte[5];
            oversizedHeader[0] = (byte)'p';
            BinaryPrimitives.WriteInt32BigEndian(oversizedHeader.AsSpan(1, 4), 4 + 5000);
            await stream.WriteAsync(oversizedHeader, cancellationToken);

            return ParseErrorFields(await ReadBackendMessageAsync(stream, cancellationToken));
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("08P01", error["C"]);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithWrongPassword_ShouldReturnFatalAuthenticationError()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var response = await StartScramExpectingErrorAsync(
                stream, "admin", "testdb", "wrong-password", cancellationToken);
            return ParseErrorFields(response);
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("28P01", error["C"]);
        Assert.Contains(
            _fixture.TenantSecurityAuditStore!.GetRecent(50),
            auditEvent => auditEvent.Principal == "admin" &&
                auditEvent.Protocol == "Binary" &&
                auditEvent.DecisionCode == "LOGIN_INVALID_PASSWORD" &&
                !auditEvent.IsAllowed);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithUnknownUser_ShouldReturnFatalAuthenticationError()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var response = await StartScramExpectingErrorAsync(
                stream, "missing-user", "testdb", "any-password", cancellationToken);
            return ParseErrorFields(response);
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("28P01", error["C"]);
        Assert.Contains(
            _fixture.TenantSecurityAuditStore!.GetRecent(50),
            auditEvent => auditEvent.Principal == "missing-user" &&
                auditEvent.Protocol == "Binary" &&
                auditEvent.DecisionCode == "LOGIN_USER_NOT_FOUND" &&
                !auditEvent.IsAllowed);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithLegacyOnlyUser_ShouldRejectScramWithoutCleartextDowngrade()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var response = await StartScramExpectingErrorAsync(
                stream, "test-user", "testdb", "test", cancellationToken);
            return ParseErrorFields(response);
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("28P01", error["C"]);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithMalformedSaslMechanism_ShouldReturnProtocolViolation()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var challenge = await RequestAuthenticationAsync(stream, "admin", "testdb", cancellationToken);
            Assert.Equal((byte)'R', challenge.Type);
            Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(challenge.Payload));
            await stream.WriteAsync(
                SaslInitialResponsePacket("PLAIN", "not-scram"), cancellationToken);
            return ParseErrorFields(await ReadBackendMessageAsync(stream, cancellationToken));
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("08P01", error["C"]);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithExplicitCleartextFallback_ShouldAllowLegacyHashLogin()
    {
        var fallbackFixture = new TestServerFixture { AllowCleartextPasswordFallback = true };
        await fallbackFixture.InitializeAsync();
        try
        {
            var messages = await ConverseAsync(fallbackFixture, async (stream, cancellationToken) =>
            {
                var challenge = await RequestAuthenticationAsync(stream, "test-user", "testdb", cancellationToken);
                Assert.Equal((byte)'R', challenge.Type);
                Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(challenge.Payload)); // explicit legacy fallback
                await stream.WriteAsync(PasswordPacket("test"), cancellationToken);
                return await ReadUntilReadyAsync(stream, cancellationToken);
            });

            var authenticationOk = Assert.Single(messages.Where(static message => message.Type == (byte)'R'));
            Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(authenticationOk.Payload));
            Assert.Equal((byte)'Z', messages[^1].Type);

            // Even with the migration fallback enabled, a SCRAM-capable user is never downgraded to cleartext.
            var adminChallenge = await ConverseAsync(fallbackFixture, async (stream, cancellationToken) =>
                await RequestAuthenticationAsync(stream, "admin", "testdb", cancellationToken));
            Assert.Equal((byte)'R', adminChallenge.Type);
            Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(adminChallenge.Payload));
        }
        finally
        {
            await fallbackFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task HandleConnectionAsync_WithNonTlsStartup_ShouldRefuseAndNotCreateSession()
    {
        var sessionsBefore = _fixture.SessionManager!.ActiveSessionCount;

        var error = await ExecuteRawConversationAsync(async (stream, cancellationToken) =>
        {
            await stream.WriteAsync(CreateStartupPacket("admin", "testdb"), cancellationToken);
            return ParseErrorFields(await ReadBackendMessageAsync(stream, cancellationToken));
        });

        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("08P01", error["C"]);
        Assert.Contains("TLS", error["M"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sessionsBefore, _fixture.SessionManager.ActiveSessionCount);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithApplicationName_ShouldEmitExpectedParameterStatuses()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
            await StartAsync(stream, cancellationToken, applicationName: "DBeaver"));

        var parameters = messages
            .Where(static message => message.Type == (byte)'S')
            .Select(ParseParameterStatus)
            .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        // Assert
        Assert.Equal("16.0", parameters["server_version"]);
        Assert.Equal("160000", parameters["server_version_num"]);
        Assert.Equal("DBeaver", parameters["application_name"]);
        Assert.Equal("admin", parameters["session_authorization"]);
        Assert.Equal("on", parameters["standard_conforming_strings"]);
        Assert.Equal("UTC", parameters["TimeZone"]);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithUnknownDatabase_ShouldReturnInvalidCatalogError()
    {
        var error = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            var response = await StartScramExpectingErrorAsync(
                stream, "admin", "missing-db", "admin123", cancellationToken);
            return ParseErrorFields(response);
        });

        // Assert
        Assert.Equal("FATAL", error["S"]);
        Assert.Equal("3D000", error["C"]);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithCreateTableQuery_ShouldReturnCreateTableCommandTag()
    {
        var commandTag = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            var queryMessages = await QueryAsync(
                stream,
                "CREATE TABLE IF NOT EXISTS phase4_command_tag_test (id INTEGER)",
                cancellationToken);
            var commandMessage = Assert.Single(queryMessages.Where(static message => message.Type == (byte)'C'));
            return ParseCommandComplete(commandMessage);
        });

        // Assert
        Assert.Equal("CREATE TABLE", commandTag);
    }

    [Fact]
    public async Task HandleConnectionAsync_WithSelectQuery_ShouldReturnSelectCommandTagWithRowCount()
    {
        var commandTag = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            var queryMessages = await QueryAsync(stream, "SELECT 1 AS value", cancellationToken);
            var commandMessage = Assert.Single(queryMessages.Where(static message => message.Type == (byte)'C'));
            return ParseCommandComplete(commandMessage);
        });

        // Assert
        Assert.Equal("SELECT 1", commandTag);
    }

    private async Task<TResult> ExecuteRawConversationAsync<TResult>(
        Func<NetworkStream, CancellationToken, Task<TResult>> clientConversationAsync)
    {
        ArgumentNullException.ThrowIfNull(clientConversationAsync);

        var cancellationToken = TestContext.Current.CancellationToken;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(endpoint.Address, endpoint.Port, cancellationToken);
            var serverClient = await listener.AcceptTcpClientAsync(cancellationToken);
            await connectTask;

            await using var handler = _fixture.CreateBinaryProtocolHandler();
            var serverTask = handler.HandleConnectionAsync(serverClient, cancellationToken);
            await using var stream = client.GetStream();

            var result = await clientConversationAsync(stream, cancellationToken);
            client.Close();
            await serverTask;
            return result;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static KeyValuePair<string, string> ParseParameterStatus(BackendMessage message)
    {
        Assert.Equal((byte)'S', message.Type);

        var parts = Encoding.UTF8.GetString(message.Payload)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

        return new KeyValuePair<string, string>(parts[0], parts[1]);
    }

    private static Dictionary<string, string> ParseErrorFields(BackendMessage message)
    {
        Assert.Equal((byte)'E', message.Type);

        Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < message.Payload.Length && message.Payload[index] != 0)
        {
            var fieldCode = Encoding.ASCII.GetString(message.Payload, index, 1);
            index++;
            var end = Array.IndexOf(message.Payload, (byte)0, index);
            var value = Encoding.UTF8.GetString(message.Payload, index, end - index);
            fields[fieldCode] = value;
            index = end + 1;
        }

        return fields;
    }

    private static string ParseCommandComplete(BackendMessage message)
    {
        Assert.Equal((byte)'C', message.Type);
        return Encoding.UTF8.GetString(message.Payload).TrimEnd('\0');
    }

    private static byte[] CreateStartupPacket(string user, string database)
    {
        var payload = new List<byte>();
        AppendInt32(payload, ProtocolVersion3);
        AppendCString(payload, "user");
        AppendCString(payload, user);
        AppendCString(payload, "database");
        AppendCString(payload, database);
        AppendCString(payload, "application_name");
        AppendCString(payload, "SharpCoreDB.Tests");
        payload.Add(0);

        var packet = new byte[payload.Count + 4];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        payload.CopyTo(packet, 4);
        return packet;
    }

    private static void AppendInt32(List<byte> buffer, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        buffer.AddRange(bytes.ToArray());
    }

    private static void AppendCString(List<byte> buffer, string value)
    {
        buffer.AddRange(Encoding.UTF8.GetBytes(value));
        buffer.Add(0);
    }
}
