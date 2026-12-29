// <copyright file="NpgsqlLoopbackServer.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A loopback listener that hands each connection Npgsql opens to the fixture's binary protocol handler.
/// </summary>
internal sealed class NpgsqlLoopbackServer : IAsyncDisposable
{
    private const string FixtureUser = "admin";
    private const string FixtureUserSecret = "admin123"; // the fixture's test user, as AuthenticationTests uses it

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _connections = [];
    private readonly Task _acceptLoop;

    public NpgsqlLoopbackServer(TestServerFixture fixture)
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = IPAddress.Loopback.ToString(),
            Port = port,
            Username = FixtureUser,
            Password = FixtureUserSecret,
            Database = "testdb",
            SslMode = SslMode.Require,
            TrustServerCertificate = true,
            Pooling = false,
            Timeout = 15,
            CommandTimeout = 30,
        }.ConnectionString;
        _acceptLoop = AcceptAsync(fixture);
    }

    public string ConnectionString { get; }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The listener stopped.
        }

        await Task.WhenAll(_connections);
        _stop.Dispose();
    }

    private async Task AcceptAsync(TestServerFixture fixture)
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            lock (_connections)
            {
                _connections.Add(ServeAsync(fixture, client));
            }
        }
    }

    private async Task ServeAsync(TestServerFixture fixture, TcpClient client)
    {
        using (client)
        {
            await using var handler = fixture.CreateBinaryProtocolHandler();
            await handler.HandleConnectionAsync(client, _stop.Token);
        }
    }
}
