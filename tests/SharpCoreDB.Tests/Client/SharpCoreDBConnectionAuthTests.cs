// <copyright file="SharpCoreDBConnectionAuthTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Tests.Client;

/// <summary>
/// The .NET client's half of issue #550: <c>Connect</c> is the login, the server answers with a JWT in
/// <c>ConnectResponse.access_token</c>, and every later call has to carry it as
/// <c>authorization: Bearer …</c> — otherwise the server's interceptor rejects it with <c>Unauthenticated</c>.
/// These facts drive the real client over a recording <see cref="CallInvoker"/>, so the metadata each call
/// produces is asserted rather than assumed (the handler is the one thing a live server cannot show us).
/// </summary>
public sealed class SharpCoreDBConnectionAuthTests
{
    private const string ConnectionString =
        "Server=localhost;Port=5001;Database=master;SSL=true;Username=admin;Password=admin123";

    [Fact]
    public async Task OpenAsync_WhenTheServerIssuesAToken_AttachesItToEveryCallAfterTheHandshake()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");

        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        Assert.Equal("session-1", connection.SessionId);
        Assert.Equal("2.3.1", connection.ServerVersion);
        Assert.Equal("token-abc", connection.AccessToken);

        // The handshake itself cannot carry a token (it is what mints one); everything after it must.
        var connectCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/Connect", StringComparison.Ordinal));
        Assert.DoesNotContain(connectCall.Headers, header => header.Key == "authorization");

        var command = connection.CreateCommand();
        command.CommandText = "UPDATE t SET v = 1";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "SELECT id FROM t";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                // Drain the stream; the assertions are about the metadata the calls produced.
            }
        }

        await command.BeginTransactionAsync();
        await command.CommitTransactionAsync("tx-1");
        await command.RollbackTransactionAsync("tx-1");

        var transaction = await connection.BeginTransactionAsync();
        await transaction.CommitAsync();
        await transaction.DisposeAsync();

        var authenticatedCalls = invoker.Calls
            .Where(call => !call.Method.EndsWith("/Connect", StringComparison.Ordinal))
            .ToList();

        Assert.True(authenticatedCalls.Count >= 7, $"expected the post-handshake calls to be recorded, got {authenticatedCalls.Count}");
        Assert.All(authenticatedCalls, call =>
            Assert.Contains(call.Headers, header => header.Key == "authorization" && header.Value == "Bearer token-abc"));

        // Proven on the method names too, so a call site that forgets the header is not hidden by the count.
        Assert.Contains(authenticatedCalls, call => call.Method.EndsWith("/ExecuteNonQuery", StringComparison.Ordinal));
        Assert.Contains(authenticatedCalls, call => call.Method.EndsWith("/ExecuteQuery", StringComparison.Ordinal));
        Assert.Contains(authenticatedCalls, call => call.Method.EndsWith("/BeginTransaction", StringComparison.Ordinal));
        Assert.Contains(authenticatedCalls, call => call.Method.EndsWith("/CommitTransaction", StringComparison.Ordinal));
        Assert.Contains(authenticatedCalls, call => call.Method.EndsWith("/RollbackTransaction", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAsync_WhenTheServerIssuesNoToken_SendsNoAuthorizationMetadata()
    {
        // An older server leaves access_token empty. The client must keep working against it instead of
        // sending "Bearer " — which would fail the header parse server-side.
        var invoker = new RecordingCallInvoker(accessToken: string.Empty);

        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        Assert.Null(connection.AccessToken);

        var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteNonQueryAsync();

        Assert.All(
            invoker.Calls.Where(call => !call.Method.EndsWith("/Connect", StringComparison.Ordinal)),
            call => Assert.DoesNotContain(call.Headers, header => header.Key == "authorization"));
    }

    [Fact]
    public async Task CloseAsync_ForgetsTheSessionAndTheToken()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");

        var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();
        await connection.CloseAsync();

        Assert.Null(connection.SessionId);
        Assert.Null(connection.AccessToken);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }
}
