// <copyright file="SharpCoreDBConnectionDisconnectTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Tests.Client;

/// <summary>
/// Issue #566: the .NET client must end its server session when it closes. Before the fix,
/// <c>CloseAsync()</c>/<c>DisposeAsync()</c> only dropped the gRPC channel and never sent the
/// <c>Disconnect</c> RPC, so a gracefully closed session — and the shared storage transaction it held —
/// lingered until the server's 30-minute reaper, and every later <c>BeginTransaction</c> from any session
/// failed with <c>"Batch update already active."</c> These facts drive the real client over a recording
/// <see cref="CallInvoker"/>, so the call the client makes (and the session it names) is asserted rather
/// than assumed.
/// </summary>
public sealed class SharpCoreDBConnectionDisconnectTests
{
    private const string ConnectionString =
        "Server=localhost;Port=5001;Database=master;SSL=true;Username=admin;Password=admin123";

    [Fact]
    public async Task DisposeAsync_WhenOpen_SendsDisconnectWithTheSessionAndToken()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.DisposeAsync();

        var disconnect = Assert.Single(
            invoker.Calls,
            call => call.Method.EndsWith("/Disconnect", StringComparison.Ordinal));
        var request = Assert.IsType<DisconnectRequest>(disconnect.Request);
        Assert.Equal("session-1", request.SessionId);
        Assert.Contains(
            disconnect.Headers,
            header => header.Key == "authorization" && header.Value == "Bearer token-abc");
    }

    [Fact]
    public async Task CloseAsync_WhenOpen_SendsDisconnectWithTheSessionAndToken()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.CloseAsync();

        var disconnect = Assert.Single(
            invoker.Calls,
            call => call.Method.EndsWith("/Disconnect", StringComparison.Ordinal));
        var request = Assert.IsType<DisconnectRequest>(disconnect.Request);
        Assert.Equal("session-1", request.SessionId);
        Assert.Contains(
            disconnect.Headers,
            header => header.Key == "authorization" && header.Value == "Bearer token-abc");
    }

    [Fact]
    public async Task DisconnectAsync_WhenOpen_SendsDisconnectAndForgetsTheSession()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.DisconnectAsync();

        Assert.Single(invoker.Calls, call => call.Method.EndsWith("/Disconnect", StringComparison.Ordinal));
        Assert.Null(connection.SessionId);
        Assert.Null(connection.AccessToken);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task DisconnectAsync_WhenCalledTwice_SendsDisconnectOnlyOnce()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.DisconnectAsync();
        await connection.DisconnectAsync();

        Assert.Single(invoker.Calls, call => call.Method.EndsWith("/Disconnect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposeAsync_WhenNeverOpened_SendsNoDisconnect()
    {
        // There is no session to end, so the close path must not invent a call (or throw).
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);

        await connection.DisposeAsync();

        Assert.DoesNotContain(invoker.Calls, call => call.Method.EndsWith("/Disconnect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposeAsync_WhenTheDisconnectFails_DoesNotThrow()
    {
        // Best effort: the channel may already be gone. The server's reaper (#563) remains the fallback,
        // but a failed goodbye must never turn Dispose into a throwing path for the caller.
        var invoker = new RecordingCallInvoker(accessToken: "token-abc", failDisconnect: true);
        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.DisposeAsync();

        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Null(connection.SessionId);
    }
}