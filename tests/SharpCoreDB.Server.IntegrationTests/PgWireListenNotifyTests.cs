// <copyright file="PgWireListenNotifyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #915 on the wire: <c>LISTEN</c>, <c>UNLISTEN</c>, <c>NOTIFY</c> and <c>SELECT pg_notify(…)</c> through the
/// endpoint, two sessions at a time — the notification arriving as a NotificationResponse while the listener is idle;
/// a NOTIFY in a transaction delivered at commit and never after a rollback; a payload over PostgreSQL's 8000 bytes
/// refused with 22023; nothing crossing into another hosted database; and Npgsql's Notification event receiving it.
/// </summary>
public sealed class PgWireListenNotifyTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task ListenThenNotify_OnAnotherSession_DeliversANotificationWhileTheListenerIsIdle()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            var listen = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();
            var notification = await ReadOneAsync(stream, ct); // sent while this connection waits for its next message
            return (Listen: listen, Notification: ParseNotification(notification));
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await QueryAsync(stream, "NOTIFY jobs, 'hello'", ct);
        });

        var (listen, notification) = await listenerTask;
        var notifier = await notifierTask;

        Assert.Contains(listen, m => m.Type == (byte)'C' && Tag(m) == "LISTEN");
        Assert.NotEqual(0, notification.ProcessId);
        Assert.Equal("jobs", notification.Channel);
        Assert.Equal("hello", notification.Payload);
        Assert.Contains(notifier, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");
    }

    [Fact]
    public async Task NotifyInACommittedTransaction_IsDeliveredAtCommitNotBefore()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource<(int ProcessId, string Channel, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();
            notified.TrySetResult(ParseNotification(await ReadOneAsync(stream, ct)));
            return true;
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            _ = await QueryAsync(stream, "BEGIN", ct);
            var notify = await QueryAsync(stream, "NOTIFY jobs, 'at-commit'", ct);
            Assert.Contains(notify, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");

            // Not yet: the transaction is open, and a NOTIFY in it commits or dies with it.
            await Task.Delay(300, ct);
            Assert.False(notified.Task.IsCompleted, "a NOTIFY in an open transaction is not delivered before its commit");

            _ = await QueryAsync(stream, "COMMIT", ct);
            return true;
        });

        await Task.WhenAll(listenerTask, notifierTask);
        var (processId, channel, payload) = await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.NotEqual(0, processId);
        Assert.Equal("jobs", channel);
        Assert.Equal("at-commit", payload);
    }

    [Fact]
    public async Task NotifyInARolledBackTransaction_IsNeverDelivered()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();

            // The first notification to arrive must be the one sent after the rollback; the probe below shows
            // nothing else was queued behind it either.
            var first = ParseNotification(await ReadOneAsync(stream, ct));
            var probe = await QueryAsync(stream, "SELECT 1", ct);
            return (First: first, Probe: probe);
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            _ = await QueryAsync(stream, "BEGIN", ct);
            _ = await QueryAsync(stream, "NOTIFY jobs, 'rolled-back'", ct);
            _ = await QueryAsync(stream, "ROLLBACK", ct);
            _ = await QueryAsync(stream, "NOTIFY jobs, 'after'", ct);
            return true;
        });

        var (first, probe) = await listenerTask;
        await notifierTask;

        Assert.Equal("after", first.Payload);
        Assert.DoesNotContain(probe, m => m.Type == (byte)'A');
    }

    [Fact]
    public async Task Unlisten_StopsDeliveryOfThatChannel()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            var unlisten = await QueryAsync(stream, "UNLISTEN jobs", ct);
            listening.TrySetResult();
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Task.Delay(200, ct);
            return (Unlisten: unlisten, Probe: await QueryAsync(stream, "SELECT 1", ct));
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var notify = await QueryAsync(stream, "NOTIFY jobs, 'x'", ct);
            notified.TrySetResult();
            return notify;
        });

        var (unlisten, probe) = await listenerTask;
        await notifierTask;

        Assert.Contains(unlisten, m => m.Type == (byte)'C' && Tag(m) == "UNLISTEN");
        Assert.DoesNotContain(probe, m => m.Type == (byte)'A');
    }

    [Fact]
    public async Task UnlistenAll_StopsDeliveryOfEveryChannel()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            _ = await QueryAsync(stream, "LISTEN other", ct);
            _ = await QueryAsync(stream, "UNLISTEN *", ct);
            listening.TrySetResult();
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Task.Delay(200, ct);
            return await QueryAsync(stream, "SELECT 1", ct);
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var first = await QueryAsync(stream, "NOTIFY jobs, 'x'", ct);
            var second = await QueryAsync(stream, "NOTIFY other, 'y'", ct);
            notified.TrySetResult();
            return (First: first, Second: second);
        });

        var probe = await listenerTask;
        var notifier = await notifierTask;

        Assert.Contains(notifier.First, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");
        Assert.Contains(notifier.Second, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");
        Assert.DoesNotContain(probe, m => m.Type == (byte)'A');
    }

    [Fact]
    public async Task PayloadOverThePostgresLimit_IsRefusedWith22023_AndTheLimitItselfIsAccepted()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();
            return ParseNotification(await ReadOneAsync(stream, ct));
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            var tooLong = await QueryAsync(stream, $"NOTIFY jobs, '{new string('x', 8001)}'", ct);
            var error = Assert.Single(tooLong, m => m.Type == (byte)'E');
            Assert.Contains("22023", Encoding.ASCII.GetString(error.Payload));

            var atLimit = await QueryAsync(stream, $"NOTIFY jobs, '{new string('y', 8000)}'", ct);
            Assert.Contains(atLimit, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");
            return true;
        });

        var received = await listenerTask;
        await notifierTask;

        Assert.Equal(8000, received.Payload.Length);
        Assert.Equal(new string('y', 8000), received.Payload);
    }

    [Fact]
    public async Task PgNotifyFunction_AnswersVoidAndNotifiesLikeNotify()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();
            return ParseNotification(await ReadOneAsync(stream, ct));
        });

        var notifierTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await QueryAsync(stream, "SELECT pg_notify('jobs', 'via-function')", ct);
        });

        var received = await listenerTask;
        var answer = await notifierTask;

        Assert.Equal("jobs", received.Channel);
        Assert.Equal("via-function", received.Payload);
        Assert.Contains(answer, m => m.Type == (byte)'T');
        var row = Assert.Single(answer, m => m.Type == (byte)'D');
        Assert.Equal(0, Assert.Single(DataRowCells(row))!.Length); // void prints as the empty string
        Assert.Contains(answer, m => m.Type == (byte)'C' && Tag(m) == "SELECT 1");
    }

    [Fact]
    public async Task ANotificationOnAnotherDatabase_NeverReachesTheListener()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var listenerTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartAsync(stream, ct); // testdb
            _ = await QueryAsync(stream, "LISTEN jobs", ct);
            listening.TrySetResult();
            await notified.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Task.Delay(200, ct);
            return await QueryAsync(stream, "SELECT 1", ct);
        });

        var otherTask = ConverseAsync(_fixture, async (stream, ct) =>
        {
            await StartOnDatabaseAsync(stream, "master", ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var notify = await QueryAsync(stream, "NOTIFY jobs, 'elsewhere'", ct);
            notified.TrySetResult();
            return notify;
        });

        var probe = await listenerTask;
        var notifyOnMaster = await otherTask;

        Assert.Contains(notifyOnMaster, m => m.Type == (byte)'C' && Tag(m) == "NOTIFY");
        Assert.DoesNotContain(probe, m => m.Type == (byte)'A');
    }

    [Fact]
    public async Task Npgsql_NotificationEvent_ReceivesANotificationSentByAnotherSession()
    {
        await using var listener = await OpenAsync();
        var received = new TaskCompletionSource<(string Channel, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Notification += (_, e) => received.TrySetResult((e.Channel, e.Payload));
        await ExecAsync(listener, "LISTEN jobs");

        await using var notifier = await OpenAsync();
        await ExecAsync(notifier, "NOTIFY jobs, 'npgsql'");

        // An idle Npgsql connection reads the socket when it next runs a command: one round trip picks the queued
        // NotificationResponse up and raises the event.
        await using (var command = new NpgsqlCommand("SELECT 1", listener))
        {
            _ = await command.ExecuteScalarAsync(Token);
        }

        var (channel, payload) = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal("jobs", channel);
        Assert.Equal("npgsql", payload);
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<BackendMessage> ReadOneAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var payload = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4)) - 4];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new BackendMessage(header[0], payload);
    }

    private static (int ProcessId, string Channel, string Payload) ParseNotification(BackendMessage message)
    {
        Assert.Equal((byte)'A', message.Type); // NotificationResponse
        var processId = BinaryPrimitives.ReadInt32BigEndian(message.Payload.AsSpan(0, 4));
        var rest = message.Payload.AsSpan(4);
        var channelEnd = rest.IndexOf((byte)0);
        var channel = Encoding.UTF8.GetString(rest[..channelEnd]);
        var payloadRest = rest[(channelEnd + 1)..];
        var payload = Encoding.UTF8.GetString(payloadRest[..payloadRest.IndexOf((byte)0)]);
        return (processId, channel, payload);
    }

    private static string Tag(BackendMessage message) => Encoding.UTF8.GetString(message.Payload).TrimEnd('\0');

    /// <summary>Sends a startup packet for a specific database and reads up to the connection's first ReadyForQuery.</summary>
    private static async Task StartOnDatabaseAsync(NetworkStream stream, string database, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(StartupPacket(database), cancellationToken);
        _ = await ReadUntilReadyAsync(stream, cancellationToken);
    }

    private static byte[] StartupPacket(string database)
    {
        List<byte> payload = [];
        AppendInt32(payload, 196608);
        foreach (var part in new[] { "user", "admin", "database", database, "client_encoding", "UTF8" })
        {
            payload.AddRange(CString(part));
        }

        payload.Add(0);
        var packet = new byte[payload.Count + 4];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        payload.CopyTo(packet, 4);
        return packet;
    }

    private static void AppendInt32(List<byte> buffer, int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        buffer.AddRange(bytes);
    }

    private static byte[] CString(string value) => [.. Encoding.UTF8.GetBytes(value), 0];
}
