// <copyright file="SharpCoreDBConnection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Net;
using System.Net.Http;
using Grpc.Core;
using Grpc.Net.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Client;

/// <summary>
/// ADO.NET-like connection to SharpCoreDB network server.
/// C# 15: Uses primary constructor for immutability.
/// </summary>
public sealed class SharpCoreDBConnection : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly CallInvoker? _callInvoker;
    private GrpcChannel? _channel;
    private DatabaseService.DatabaseServiceClient? _client;
    private ConnectionState _state = ConnectionState.Closed;
    private readonly Lock _stateLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBConnection"/> class.
    /// </summary>
    /// <param name="connectionString">
    /// Connection string format: "Server=localhost;Port=5001;Database=mydb;SSL=true;Username=admin;Password=***"
    /// </param>
    public SharpCoreDBConnection(string connectionString)
        : this(connectionString, callInvoker: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBConnection"/> class over a caller-supplied
    /// gRPC invoker, instead of the channel this type would build from the connection string.
    /// </summary>
    /// <param name="connectionString">
    /// Connection string. With an invoker the transport-related keys are ignored — the invoker already owns the
    /// address, the credentials and the HTTP handler — while <c>Database</c>, <c>Username</c> and
    /// <c>Password</c> still drive the <c>Connect</c> handshake.
    /// </param>
    /// <param name="callInvoker">
    /// The invoker to send calls through (a <see cref="GrpcChannel"/>, or a channel you have already configured
    /// with client certificates, retry policy or a custom <c>HttpHandler</c>). The connection does not dispose it.
    /// </param>
    public SharpCoreDBConnection(string connectionString, CallInvoker? callInvoker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _callInvoker = callInvoker;
        ConnectionStringParser = new ConnectionStringParser(connectionString);
    }

    /// <summary>
    /// Gets the connection string parser.
    /// </summary>
    public ConnectionStringParser ConnectionStringParser { get; }

    /// <summary>
    /// Gets the current connection state.
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// Gets the server version (available after connection).
    /// </summary>
    public string? ServerVersion { get; private set; }

    /// <summary>
    /// Gets the session ID (available after connection).
    /// </summary>
    public string? SessionId { get; private set; }

    /// <summary>
    /// Gets the JWT bearer token the server issued for this session during <see cref="OpenAsync"/>
    /// (available after connection). It is attached to every call as <c>authorization</c> metadata — the
    /// server's gRPC interceptor accepts only a token or a client certificate for the methods that are not
    /// public, so without it every call after <c>Connect</c> was rejected with <c>Unauthenticated</c>.
    /// </summary>
    public string? AccessToken { get; private set; }

    /// <summary>
    /// Opens the connection to the SharpCoreDB server.
    /// </summary>
    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_state != ConnectionState.Closed)
            {
                throw new InvalidOperationException($"Connection is already {_state}");
            }

            _state = ConnectionState.Connecting;
        }

        try
        {
            if (_callInvoker is not null)
            {
                // A caller-supplied invoker already carries the address and the transport configuration.
                _client = new DatabaseService.DatabaseServiceClient(_callInvoker);
            }
            else
            {
                var address = ConnectionStringParser.ServerAddress;

                var handler = new SocketsHttpHandler
                {
                    EnableMultipleHttp2Connections = true,
                    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                    KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                    KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
                    KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
                };

                var channelOptions = new GrpcChannelOptions
                {
                    HttpHandler = handler,
                    MaxReceiveMessageSize = 100 * 1024 * 1024,
                    MaxSendMessageSize = 100 * 1024 * 1024,
                    HttpVersion = ConnectionStringParser.PreferHttp3 ? HttpVersion.Version30 : HttpVersion.Version20,
                    HttpVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
                };

                _channel = GrpcChannel.ForAddress(address, channelOptions);
                _client = new DatabaseService.DatabaseServiceClient(_channel);
            }

            var connectResponse = await _client.ConnectAsync(new ConnectRequest
            {
                DatabaseName = ConnectionStringParser.Database ?? "master",
                UserName = ConnectionStringParser.Username ?? "anonymous",
                Password = ConnectionStringParser.Password ?? string.Empty,
                ClientName = "SharpCoreDB.Client",
                ClientVersion = "1.5.0",
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (connectResponse.Status != ConnectionStatus.Success)
            {
                throw new InvalidOperationException($"Connection rejected by server: {connectResponse.Status}");
            }

            SessionId = connectResponse.SessionId;
            ServerVersion = connectResponse.ServerVersion;
            AccessToken = string.IsNullOrWhiteSpace(connectResponse.AccessToken)
                ? null
                : connectResponse.AccessToken;

            lock (_stateLock)
            {
                _state = ConnectionState.Open;
            }
        }
        catch (InvalidOperationException)
        {
            lock (_stateLock)
            {
                _state = ConnectionState.Closed;
            }

            await CleanupResourcesAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Closes the connection, ending its server session first (issue #566).
    /// <para>
    /// A graceful close sends a best-effort <c>Disconnect</c> before dropping the channel, so the session
    /// — and the shared storage transaction it may hold — is released immediately instead of lingering
    /// until the server's 30-minute reaper. A client that truly vanishes (no close, killed process,
    /// dropped network) is still reclaimed by that reaper, which is the #563 guarantee.
    /// </para>
    /// </summary>
    public async Task CloseAsync()
    {
        lock (_stateLock)
        {
            if (_state == ConnectionState.Closed)
            {
                return;
            }

            _state = ConnectionState.Closed;
        }

        await DisconnectSessionBestEffortAsync(CancellationToken.None).ConfigureAwait(false);
        await CleanupResourcesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Ends this connection's server session explicitly (issue #566), releasing the storage transaction it
    /// may hold so a later <c>BeginTransaction</c> from any session can proceed without waiting for the
    /// 30-minute reaper. The attempt is best effort: a channel that is already gone, or a session the
    /// server already reaped, never makes this method throw. The connection is closed afterwards.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the disconnect attempt.</param>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_state == ConnectionState.Closed)
            {
                return;
            }

            _state = ConnectionState.Closed;
        }

        await DisconnectSessionBestEffortAsync(cancellationToken).ConfigureAwait(false);
        await CleanupResourcesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a new command for this connection.
    /// </summary>
    public SharpCoreDBCommand CreateCommand()
    {
        if (_client == null)
        {
            throw new InvalidOperationException("Connection not open");
        }

        return new SharpCoreDBCommand(this, _client);
    }

    /// <summary>
    /// Begins a new transaction.
    /// </summary>
    public async Task<SharpCoreDBTransaction> BeginTransactionAsync(
        SharpCoreDB.Server.Protocol.IsolationLevel isolationLevel = SharpCoreDB.Server.Protocol.IsolationLevel.ReadCommitted,
        CancellationToken cancellationToken = default)
    {
        if (_state != ConnectionState.Open)
        {
            throw new InvalidOperationException("Connection is not open");
        }

        if (_client is null)
        {
            throw new InvalidOperationException("Client not initialized");
        }

        var txRequest = new BeginTxRequest
        {
            SessionId = SessionId ?? throw new InvalidOperationException("Connection not open"),
            IsolationLevel = isolationLevel,
            TimeoutMs = 300000,
        };

        var response = await _client.BeginTransactionAsync(
            txRequest,
            headers: CreateAuthHeaders(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SharpCoreDBTransaction(this, _client, response.TransactionId);
    }

    /// <summary>
    /// Reads the schema of the session's database over gRPC — the client-side counterpart of the server's
    /// <c>GetSchema</c> RPC (issue #559). Before this, a consumer had to open a second, raw
    /// <c>DatabaseService.DatabaseServiceClient</c> channel and re-attach the bearer token by hand.
    /// </summary>
    /// <param name="tableName">Optional table filter; <c>null</c> or empty means every table.</param>
    /// <param name="includeIndexes">Whether the response should carry index definitions.</param>
    /// <param name="includeConstraints">Whether the response should carry PK/UNIQUE/CHECK constraints.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The server's <see cref="SchemaResponse"/>: tables with real column types, nullability, ordinals, keys,
    /// constraints and (optionally) indexes, plus the documented <c>row_id_column</c> for keyless tables.
    /// </returns>
    public async Task<SchemaResponse> GetSchemaAsync(
        string? tableName = null,
        bool includeIndexes = true,
        bool includeConstraints = true,
        CancellationToken cancellationToken = default,
        bool includeCreateTableScript = false)
    {
        if (_state != ConnectionState.Open)
        {
            throw new InvalidOperationException("Connection is not open");
        }

        if (_client is null)
        {
            throw new InvalidOperationException("Client not initialized");
        }

        var request = new SchemaRequest
        {
            SessionId = SessionId ?? throw new InvalidOperationException("Connection not open"),
            TableName = tableName ?? string.Empty,
            IncludeIndexes = includeIndexes,
            IncludeConstraints = includeConstraints,
            // Issue #574: ask for the round-trip DDL when the caller wants to script the table.
            IncludeCreateTableScript = includeCreateTableScript,
        };

        return await _client.GetSchemaAsync(
            request,
            headers: CreateAuthHeaders(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the per-call metadata this connection sends: the bearer token from <see cref="OpenAsync"/>
    /// when the server issued one, nothing otherwise (which keeps the handshake itself working).
    /// </summary>
    internal Metadata CreateAuthHeaders()
    {
        var headers = new Metadata();
        if (!string.IsNullOrWhiteSpace(AccessToken))
        {
            headers.Add("authorization", $"Bearer {AccessToken}");
        }

        return headers;
    }

    /// <summary>
    /// Sends a best-effort <c>Disconnect</c> for the current session while the client, channel, session id
    /// and token are still available (issue #566). Failures are swallowed on purpose — the connection is
    /// closing, so a dead channel must not turn <see cref="DisposeAsync"/> into a throwing path — and a
    /// short internal timeout keeps a half-open channel from stalling the close. The server's reaper stays
    /// the fallback for a client that disappears without ever calling this (issue #563).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token supplied by an explicit <see cref="DisconnectAsync"/>.</param>
    private async Task DisconnectSessionBestEffortAsync(CancellationToken cancellationToken)
    {
        var client = _client;
        var sessionId = SessionId;
        if (client is null || string.IsNullOrWhiteSpace(sessionId) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));

            _ = await client.DisconnectAsync(
                new DisconnectRequest { SessionId = sessionId },
                headers: CreateAuthHeaders(),
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort: a vanished channel or an already-reaped session must not make Close/Dispose throw.
            // The server's 30-minute expiry sweep (#563) still reclaims a client that truly disappeared.
        }
    }

    private async Task CleanupResourcesAsync()
    {
        if (_channel is not null)
        {
            _channel.Dispose();
            _channel = null;
        }

        _client = null;
        SessionId = null;
        AccessToken = null;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Connection state enumeration.
/// </summary>
public enum ConnectionState
{
    Closed,
    Connecting,
    Open,
    Executing,
    Fetching,
}

/// <summary>
/// Parses SharpCoreDB connection strings.
/// C# 15: Primary constructor for immutable parser.
/// </summary>
public sealed class ConnectionStringParser(string connectionString)
{
    private readonly Dictionary<string, string> _parameters = ParseConnectionString(connectionString);

    /// <summary>Gets the server address (e.g., https://localhost:5001).</summary>
    public string ServerAddress
    {
        get
        {
            var server = GetParameter("Server", "localhost");
            var port = GetParameter("Port", "5001");
            var useSsl = GetParameter("SSL", "true").Equals("true", StringComparison.OrdinalIgnoreCase);
            var protocol = useSsl ? "https" : "http";
            return $"{protocol}://{server}:{port}";
        }
    }

    /// <summary>Prefer HTTP/3 transport for gRPC when available.</summary>
    public bool PreferHttp3 => GetParameter("PreferHttp3", "true").Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the database name.</summary>
    public string? Database => GetParameter("Database");

    /// <summary>Gets the username.</summary>
    public string? Username => GetParameter("Username");

    /// <summary>Gets the password.</summary>
    public string? Password => GetParameter("Password");

    private string GetParameter(string key, string defaultValue)
    {
        return _parameters.TryGetValue(key, out var value) ? value : defaultValue;
    }

    private string? GetParameter(string key)
    {
        return _parameters.TryGetValue(key, out var value) ? value : null;
    }

    private static Dictionary<string, string> ParseConnectionString(string connectionString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            var keyValue = part.Split('=', 2);
            if (keyValue.Length == 2)
            {
                result[keyValue[0].Trim()] = keyValue[1].Trim();
            }
        }

        return result;
    }
}
