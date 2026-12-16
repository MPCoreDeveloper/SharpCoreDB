// <copyright file="BinaryProtocolTestClient.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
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
        Func<NetworkStream, CancellationToken, Task<TResult>> conversationAsync)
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

            var conversationFailed = false;
            try
            {
                return await conversationAsync(stream, cancellationToken);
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

    /// <summary>Sends the startup packet and reads up to the first ReadyForQuery.</summary>
    public static async Task StartAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(StartupPacket("admin", "testdb"), cancellationToken);
        _ = await ReadUntilReadyAsync(stream, cancellationToken);
    }

    /// <summary>Sends a simple query and returns every message up to and including ReadyForQuery.</summary>
    public static async Task<List<BackendMessage>> QueryAsync(NetworkStream stream, string sql, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(Packet('Q', CString(sql)), cancellationToken);
        return await ReadUntilReadyAsync(stream, cancellationToken);
    }

    /// <summary>Reads backend messages up to and including ReadyForQuery.</summary>
    public static async Task<List<BackendMessage>> ReadUntilReadyAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        List<BackendMessage> messages = [];
        while (true)
        {
            var header = new byte[5];
            await stream.ReadExactlyAsync(header, cancellationToken);
            var payload = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4)) - 4];
            await stream.ReadExactlyAsync(payload, cancellationToken);
            messages.Add(new BackendMessage(header[0], payload));
            if (header[0] == (byte)'Z')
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

    private static byte[] StartupPacket(string user, string database)
    {
        List<byte> payload = [];
        AppendInt32(payload, ProtocolVersion3);
        foreach (var part in new[] { "user", user, "database", database, "client_encoding", "UTF8" })
        {
            payload.AddRange(CString(part));
        }

        payload.Add(0);
        var packet = new byte[payload.Count + 4];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        payload.CopyTo(packet, 4);
        return packet;
    }

    private static byte[] Packet(char type, byte[] payload)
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
