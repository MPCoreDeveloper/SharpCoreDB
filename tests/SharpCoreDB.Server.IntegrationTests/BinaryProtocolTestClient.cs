// <copyright file="BinaryProtocolTestClient.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A PostgreSQL wire-protocol client for tests: frontend packets, backend message reading and a conversation
/// against a <see cref="TestServerFixture"/>'s binary protocol handler over a loopback socket.
/// </summary>
internal static class BinaryProtocolTestClient
{
    private const int ProtocolVersion3 = 196608;

    private static readonly TimeSpan ConversationTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A backend message: its type byte and its payload.</summary>
    internal readonly record struct BackendMessage(byte Type, byte[] Payload);

    /// <summary>Runs a client conversation against the fixture's binary protocol handler.</summary>
    public static async Task<TResult> ConverseAsync<TResult>(
        TestServerFixture fixture,
        Func<Stream, CancellationToken, Task<TResult>> conversationAsync)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(conversationAsync);

        // A server that stops answering mid-conversation fails the test instead of hanging the run.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(ConversationTimeout);
        var cancellationToken = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(endpoint.Address, endpoint.Port, cancellationToken);
            var serverClient = await listener.AcceptTcpClientAsync(cancellationToken);
            await connectTask;

            await using var handler = fixture.CreateBinaryProtocolHandler();
            var serverTask = handler.HandleConnectionAsync(serverClient, cancellationToken);
            await using var stream = client.GetStream();
            await using var tlsStream = await NegotiateTlsAsync(stream, cancellationToken);

            var conversationFailed = false;
            try
            {
                return await conversationAsync(tlsStream, cancellationToken);
            }
            catch (Exception)
            {
                conversationFailed = true;
                throw;
            }
            finally
            {
                // Close the client and await the handler task on EVERY outcome (issue #701). A conversation that threw
                // used to skip both: the handler stayed in its read loop while the client socket and the handler were
                // disposed underneath it, so the server side failed on a socket that had been torn down — one fault
                // turned into a cluster of failures and a live reader was left behind for the rest of the run.
                client.Close();
                try
                {
                    await serverTask;
                }
                catch (Exception) when (conversationFailed || cancellationToken.IsCancellationRequested)
                {
                    // The conversation already failed or timed out; the handler seeing the peer go away is its
                    // consequence, not a second failure to report.
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Sends PostgreSQL's SSLRequest, verifies the server accepts TLS, and wraps the transport in an
    /// authenticated <see cref="SslStream"/>. Certificate validation is intentionally bypassed because the
    /// loopback fixture uses a self-signed test certificate.
    /// </summary>
    public static async Task<SslStream> NegotiateTlsAsync(
        Stream stream,
        CancellationToken cancellationToken,
        bool leaveInnerStreamOpen = false)
    {
        var request = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(0, 4), 8);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(4, 4), 80877103);
        await stream.WriteAsync(request, cancellationToken);

        var response = new byte[1];
        await stream.ReadExactlyAsync(response, cancellationToken);
        Assert.Equal((byte)'S', response[0]);

        var tlsStream = new SslStream(stream, leaveInnerStreamOpen);
        try
        {
            await tlsStream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                },
                cancellationToken);
            return tlsStream;
        }
        catch
        {
            await tlsStream.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Sends the startup packet, answers the server's cleartext password challenge (inside the established
    /// TLS stream), and reads every startup response up to the first ReadyForQuery.
    /// </summary>
    public static async Task<List<BackendMessage>> StartAsync(
        Stream stream,
        CancellationToken cancellationToken,
        string user = "admin",
        string database = "testdb",
        string password = "admin123",
        string applicationName = "SharpCoreDB.Tests")
    {
        await stream.WriteAsync(StartupPacket(user, database, applicationName), cancellationToken);
        var authRequest = await ReadBackendMessageAsync(stream, cancellationToken);
        Assert.Equal((byte)'R', authRequest.Type);
        Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(authRequest.Payload)); // AuthenticationCleartextPassword

        await stream.WriteAsync(PasswordPacket(password), cancellationToken);
        return await ReadUntilReadyAsync(stream, cancellationToken);
    }

    /// <summary>Builds a PostgreSQL PasswordMessage packet.</summary>
    public static byte[] PasswordPacket(string password) => Packet('p', CString(password));

    /// <summary>Reads one backend protocol message.</summary>
    public static async Task<BackendMessage> ReadBackendMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        var payload = new byte[Math.Max(0, length - 4)];
        if (payload.Length > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken);
        }

        return new BackendMessage(header[0], payload);
    }

    /// <summary>Sends a simple query and returns every message up to and including ReadyForQuery.</summary>
    public static async Task<List<BackendMessage>> QueryAsync(Stream stream, string sql, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Packet('Q', CString(sql)), cancellationToken);
        return await ReadUntilReadyAsync(stream, cancellationToken);
    }

    /// <summary>Reads backend messages up to and including ReadyForQuery.</summary>
    public static async Task<List<BackendMessage>> ReadUntilReadyAsync(Stream stream, CancellationToken cancellationToken)
    {
        List<BackendMessage> messages = [];
        while (true)
        {
            var message = await ReadBackendMessageAsync(stream, cancellationToken);
            messages.Add(message);
            if (message.Type == (byte)'Z')
            {
                return messages;
            }
        }
    }

    /// <summary>Reads a DataRow's cells; a SQL NULL (length -1) is <see langword="null"/>.</summary>
    public static List<byte[]?> DataRowCells(BackendMessage message)
    {
        Assert.Equal((byte)'D', message.Type);

        var payload = message.Payload;
        var count = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(0, 2));
        var offset = 2;
        List<byte[]?> cells = new(count);
        for (var i = 0; i < count; i++)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset, 4));
            offset += 4;
            if (length == -1)
            {
                cells.Add(null);
                continue;
            }

            cells.Add(payload.AsSpan(offset, length).ToArray());
            offset += length;
        }

        return cells;
    }

    /// <summary>Reads a RowDescription's field names.</summary>
    public static List<string> RowDescriptionNames(BackendMessage message)
    {
        Assert.Equal((byte)'T', message.Type);

        var payload = message.Payload;
        var count = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(0, 2));
        var offset = 2;
        List<string> names = new(count);
        for (var i = 0; i < count; i++)
        {
            var end = Array.IndexOf(payload, (byte)0, offset);
            names.Add(Encoding.UTF8.GetString(payload, offset, end - offset));
            offset = end + 1 + 18; // table oid, column number, type oid, type size, type modifier, format code
        }

        return names;
    }

    /// <summary>Builds a Parse packet for an unnamed or named statement with no declared parameter types.</summary>
    public static byte[] ParsePacket(string statementName, string sql)
        => Packet('P', [.. CString(statementName), .. CString(sql), 0, 0]);

    /// <summary>Builds a Bind packet with text parameters (a <see langword="null"/> value is SQL NULL).</summary>
    public static byte[] BindPacket(string portalName, string statementName, params string?[] parameters)
        => BindPacket(portalName, statementName, [], parameters);

    /// <summary>
    /// Builds a Bind packet with text parameters and the result format codes to ask for: none (all text), one (for
    /// every column) or one per column, 0 for text and 1 for binary.
    /// </summary>
    public static byte[] BindPacket(string portalName, string statementName, short[] resultFormats, params string?[] parameters)
    {
        List<byte> payload = [.. CString(portalName), .. CString(statementName)];
        AppendInt16(payload, 0); // parameter format codes: all text
        AppendInt16(payload, (short)parameters.Length);
        foreach (var parameter in parameters)
        {
            if (parameter is null)
            {
                AppendInt32(payload, -1);
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(parameter);
            AppendInt32(payload, bytes.Length);
            payload.AddRange(bytes);
        }

        AppendInt16(payload, (short)resultFormats.Length);
        foreach (var format in resultFormats)
        {
            AppendInt16(payload, format);
        }

        return Packet('B', [.. payload]);
    }

    /// <summary>Reads a RowDescription's fields: name, type OID and format code.</summary>
    public static List<(string Name, int TypeOid, short Format)> RowDescriptionFields(BackendMessage message)
    {
        Assert.Equal((byte)'T', message.Type);

        var payload = message.Payload;
        var count = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(0, 2));
        var offset = 2;
        List<(string, int, short)> fields = new(count);
        for (var i = 0; i < count; i++)
        {
            var end = Array.IndexOf(payload, (byte)0, offset);
            var name = Encoding.UTF8.GetString(payload, offset, end - offset);
            offset = end + 1;
            var typeOid = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(offset + 6, 4));
            var format = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(offset + 16, 2));
            fields.Add((name, typeOid, format));
            offset += 18; // table oid, column number, type oid, type size, type modifier, format code
        }

        return fields;
    }

    /// <summary>Builds a Describe packet: <c>'S'</c> for a statement, <c>'P'</c> for a portal.</summary>
    public static byte[] DescribePacket(char kind, string name) => Packet('D', [(byte)kind, .. CString(name)]);

    /// <summary>Builds an Execute packet with no row limit.</summary>
    public static byte[] ExecutePacket(string portalName) => Packet('E', [.. CString(portalName), 0, 0, 0, 0]);

    /// <summary>Builds a Sync packet.</summary>
    public static byte[] SyncPacket() => Packet('S', []);

    public static byte[] StartupPacket(string user, string database, string applicationName = "SharpCoreDB.Tests")
    {
        List<byte> payload = [];
        AppendInt32(payload, ProtocolVersion3);
        foreach (var part in new[] { "user", user, "database", database, "application_name", applicationName, "client_encoding", "UTF8" })
        {
            payload.AddRange(CString(part));
        }

        payload.Add(0);
        var packet = new byte[payload.Count + 4];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        payload.CopyTo(packet, 4);
        return packet;
    }

    public static byte[] Packet(char type, byte[] payload)
    {
        var packet = new byte[payload.Length + 5];
        packet[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1, 4), payload.Length + 4);
        payload.CopyTo(packet.AsSpan(5));
        return packet;
    }

    private static byte[] CString(string value) => [.. Encoding.UTF8.GetBytes(value), 0];

    private static void AppendInt16(List<byte> buffer, short value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        buffer.AddRange(bytes.ToArray());
    }

    private static void AppendInt32(List<byte> buffer, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        buffer.AddRange(bytes.ToArray());
    }
}
