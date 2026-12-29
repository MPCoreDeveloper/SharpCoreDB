// <copyright file="PgWireSessionLifecycleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #925: a PostgreSQL client that closes its connection has to give its session back. The binary protocol
/// handler created the session on startup but never removed it on close, so a connection opened and closed one at a
/// time still counted against the tenant's active-session quota until <c>SessionReaperService</c> expired it 30
/// minutes later. With the default quota of 100 the server then refused every login, and reported it as an
/// authentication failure.
/// </summary>
public sealed class PgWireSessionLifecycleTests : IAsyncLifetime
{
    private const int ProtocolVersion3 = 196608;

    // ServerConfiguration.TenantQuotaConfiguration's default, which the fixture does not override.
    private const int SessionQuota = 100;

    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer _server = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task ClosedConnections_ReleaseTheirSession_SoMoreThanTheQuotaCanConnectOneAtATime()
    {
        // The reporter's loop: Pooling=false, open / SELECT 1 / close, one connection at a time. On the reported
        // build the 101st OpenAsync failed with 08006 because none of the first 100 sessions was ever removed.
        var baseline = _fixture.SessionManager!.ActiveSessionCount;

        for (var i = 1; i <= SessionQuota + 20; i++)
        {
            await using var connection = new NpgsqlConnection(_server.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            Assert.Equal(1, await command.ExecuteScalarAsync());
        }

        // Closing a connection ends its handler asynchronously, so the last removal can trail the client's Dispose
        // by a moment: poll for the count to come back to where it started.
        await WaitForActiveSessionsAsync(baseline);
        Assert.Equal(baseline, _fixture.SessionManager.ActiveSessionCount);
    }

    [Fact]
    public async Task SessionQuotaExceeded_Answers53300_ToNpgsql()
    {
        await FillSessionQuotaAsync();

        await using var connection = new NpgsqlConnection(_server.ConnectionString);
        var error = await Assert.ThrowsAsync<PostgresException>(() => connection.OpenAsync());

        Assert.Equal("53300", error.SqlState);
        Assert.Equal("sorry, too many clients already", error.MessageText);
    }


    [Fact]
    public async Task SessionQuotaExceeded_IsWrittenAsFatal53300_AndLoggedAsARefusedConnection()
    {
        await FillSessionQuotaAsync();

        var logger = new CapturingLogger<BinaryProtocolHandler>();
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

            await using var handler = _fixture.CreateBinaryProtocolHandler(logger);
            var serverTask = handler.HandleConnectionAsync(serverClient, cancellationToken);
            await using var rawStream = client.GetStream();
            await using var stream = await NegotiateTlsAsync(rawStream, cancellationToken);

            await stream.WriteAsync(CreateStartupPacket("admin", "testdb"), cancellationToken);
            var challenge = await ReadBackendMessageAsync(stream, cancellationToken);
            Assert.Equal((byte)'R', challenge.Type);
            Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(challenge.Payload));
            await stream.WriteAsync(PasswordPacket("admin123"), cancellationToken);
            var error = ParseErrorFields(await ReadBackendMessageAsync(stream, cancellationToken));

            Assert.Equal("FATAL", error["S"]);
            Assert.Equal("53300", error["C"]);
            Assert.Equal("sorry, too many clients already", error["M"]);

            client.Close();
            await serverTask;

            // The log names the real cause — the tenant quota — and not a failed authentication.
            Assert.Contains(
                logger.Messages,
                message => message.Contains("TENANT_MAX_ACTIVE_SESSIONS_EXCEEDED", StringComparison.Ordinal));
            Assert.DoesNotContain(
                logger.Messages,
                message => message.Contains("Authentication failed for user", StringComparison.Ordinal));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Fills the tenant's session quota with sessions of the tenant the wire login lands in ("default").</summary>
    private async Task FillSessionQuotaAsync()
    {
        while (_fixture.SessionManager!.ActiveSessionCount < SessionQuota)
        {
            await _fixture.CreateSessionAsync();
        }
    }

    private async Task WaitForActiveSessionsAsync(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_fixture.SessionManager!.ActiveSessionCount > expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
    }

    private static async Task<BackendMessage> ReadBackendMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);

        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        var payload = new byte[length - 4];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new BackendMessage(header[0], payload);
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
