// <copyright file="TestHelpers.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Minimal ServerCallContext for unit/integration testing without a real gRPC server.
/// C# 15: Collection expressions, primary constructor patterns.
/// </summary>
public sealed class TestServerCallContext : ServerCallContext
{
    private readonly Metadata _requestHeaders = [];
    private readonly Metadata _responseTrailers = [];
    private readonly CancellationToken _cancellationToken;
    private readonly string _method;

    private TestServerCallContext(
        CancellationToken cancellationToken,
        string method,
        IEnumerable<KeyValuePair<string, string>>? requestHeaders)
    {
        _cancellationToken = cancellationToken;
        _method = method;

        if (requestHeaders is not null)
        {
            foreach (var (key, value) in requestHeaders)
            {
                _requestHeaders.Add(key, value);
            }
        }
    }

    /// <summary>
    /// Creates a new test context with optional cancellation, a gRPC method name and request metadata.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="method">
    /// The gRPC method the call targets, in wire form (<c>/sharpcoredb.v1.DatabaseService/Connect</c>).
    /// Defaults to <c>/test/Method</c>, which matches no real method.
    /// </param>
    /// <param name="requestHeaders">Request metadata (for example <c>authorization: Bearer …</c>).</param>
    public static TestServerCallContext Create(
        CancellationToken cancellationToken = default,
        string method = "/test/Method",
        IEnumerable<KeyValuePair<string, string>>? requestHeaders = null) =>
        new(cancellationToken, method, requestHeaders);

    protected override string MethodCore => _method;
    protected override string HostCore => "localhost";
    protected override string PeerCore => "127.0.0.1:0";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => _requestHeaders;
    protected override CancellationToken CancellationTokenCore => _cancellationToken;
    protected override Metadata ResponseTrailersCore => _responseTrailers;
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore =>
        new(string.Empty, new Dictionary<string, List<AuthProperty>>());

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
        throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
        Task.CompletedTask;
}

/// <summary>
/// In-memory IServerStreamWriter for capturing gRPC server-streaming responses.
/// C# 15: Collection expressions.
/// </summary>
/// <typeparam name="T">Response message type.</typeparam>
public sealed class TestServerStreamWriter<T> : IServerStreamWriter<T>
{
    private readonly List<T> _responses = [];
    private readonly Lock _lock = new();

    /// <summary>Gets all captured response messages.</summary>
    public IReadOnlyList<T> Responses
    {
        get
        {
            lock (_lock)
            {
                return [.. _responses];
            }
        }
    }

    /// <inheritdoc />
    public WriteOptions? WriteOptions { get; set; }

    /// <inheritdoc />
    public Task WriteAsync(T message)
    {
        lock (_lock)
        {
            _responses.Add(message);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes a message with cancellation support (gRPC overload).
    /// </summary>
    public Task WriteAsync(T message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return WriteAsync(message);
    }
}
