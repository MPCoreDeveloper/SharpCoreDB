// <copyright file="BinaryProtocolHandler.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Services;
using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Notifications;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Globalization;
using System.Text;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Handles PostgreSQL-compatible binary protocol connections.
/// Implements the PostgreSQL wire protocol for maximum compatibility.
/// C# 15: Uses primary constructor and collection expressions.
/// </summary>
public sealed class BinaryProtocolHandler(
    DatabaseRegistry databaseRegistry,
    SessionManager sessionManager,
    UserAuthenticationService authService,
    TenantAuthorizationPolicyService tenantAuthorizationPolicyService,
    PgCatalogService pgCatalogService,
    MetricsCollector metricsCollector,
    ILogger<BinaryProtocolHandler> logger,
    BinaryProtocolTlsOptions tlsOptions,
    DatabaseAuthorizationService? databaseAuthorizationService = null,
    RowLevelPolicyEngine? rowLevelPolicyEngine = null,
    TenantQuotaEnforcementService? tenantQuotaEnforcementService = null,
    RowLevelPolicyRepository? rowLevelPolicyRepository = null) : IAsyncDisposable
{
    private readonly DatabaseRegistry _databaseRegistry = databaseRegistry;
    private readonly SessionManager _sessionManager = sessionManager;
    private readonly UserAuthenticationService _authService = authService;
    private readonly TenantAuthorizationPolicyService _tenantAuthorizationPolicyService = tenantAuthorizationPolicyService;
    private readonly PgCatalogService _pgCatalogService = pgCatalogService;
    private readonly MetricsCollector _metricsCollector = metricsCollector;
    private readonly DatabaseAuthorizationService? _databaseAuthorizationService = databaseAuthorizationService;
    private readonly RowLevelPolicyEngine? _rowLevelPolicyEngine = rowLevelPolicyEngine;
    private readonly TenantQuotaEnforcementService? _tenantQuotaEnforcementService = tenantQuotaEnforcementService;
    private readonly RowLevelPolicyRepository? _rowLevelPolicyRepository = rowLevelPolicyRepository;
    private readonly ILogger<BinaryProtocolHandler> _logger = logger;
    private readonly BinaryProtocolTlsOptions _tlsOptions = tlsOptions;
    private readonly PgWireStatementAuthorizer _statementAuthorizer = new(
        tenantAuthorizationPolicyService,
        databaseAuthorizationService,
        logger);

    // PostgreSQL protocol constants
    private const int ProtocolVersion3 = 196608; // 3.0
    private const int CancelRequestCode = 80877102;
    private const int SslRequestCode = 80877103;
    private const int GssEncRequestCode = 80877104;
    private const int MaxStartupPacketLength = 10_000;
    private const int MaxPasswordMessageLength = 1024;
    private const int MaxSaslMessageLength = 4096;
    private const int SaslMechanismNameMaxLength = 64;
    private const string ProtocolViolationState = "08P01";
    private const string AnonymousUser = "anonymous";
    private const string RollbackCommand = "ROLLBACK";

    // Prepared statement store: processId → { statementName → (sql, parameters) }
    private readonly ConcurrentDictionary<int, Dictionary<string, PreparedPortal>> _preparedStatements = new();

    // Cancel support: processId → CancellationTokenSource
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _activeCancellations = new();

    /// <summary>
    /// Handles a binary protocol connection.
    /// </summary>
    /// <param name="client">Connected TCP client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken = default)
    {
        var clientAddress = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        _logger.LogInformation("Binary protocol connection from {ClientAddress}", clientAddress);
        _metricsCollector.RecordConnectionOpened("binary");
        PgWireTransaction? transaction = null;
        ClientSession? session = null;
        Stream? networkStream = null;
        SslStream? tlsStream = null;

        try
        {
            networkStream = client.GetStream();

            // Startup is accepted only over TLS. The negotiation reads raw PostgreSQL startup packets,
            // upgrades on SSLRequest and refuses a plaintext startup before any credential or database
            // handling takes place.
            var negotiation = await NegotiateStartupAsync(networkStream, cancellationToken);
            tlsStream = negotiation.TlsStream;

            if (negotiation.TlsRequired)
            {
                using var errorWriter = new BinaryProtocolWriter(networkStream);
                await errorWriter.WriteFatalErrorResponseAsync(
                    ProtocolViolationState, "TLS is required for binary protocol connections", cancellationToken);
                return;
            }

            var startupMessage = negotiation.Startup;
            if (startupMessage == null)
            {
                return; // Connection closed or invalid
            }

            Stream stream = tlsStream ?? networkStream;
            using var reader = new BinaryProtocolReader(stream);
            using var writer = new BinaryProtocolWriter(stream);

            // Authenticate and create session
            session = await AuthenticateAndCreateSessionAsync(startupMessage, reader, writer, cancellationToken);
            if (session == null)
            {
                return; // Authentication failed
            }

            transaction = new PgWireTransaction(session);

            // The settings the startup packet gives (options='-c default_transaction_read_only=on' ...), as PostgreSQL
            // applies them before the connection is ready; one the server cannot honour ends the connection, as there.
            transaction.Settings.SetSuperuser(session.Role == DatabaseRole.Admin);
            if (transaction.Settings.ApplyStartup(startupMessage.Parameters, session.UserName ?? startupMessage.User) is { } refused)
            {
                await writer.WriteFatalErrorResponseAsync(refused.ErrorCode!, refused.ErrorMessage!, cancellationToken);
                return;
            }

            await writer.WriteParameterStatusAsync(
                "default_transaction_read_only", transaction.Settings.ReadOnly ? "on" : "off", cancellationToken);

            // Send ready for query
            await writer.WriteReadyForQueryAsync('I', cancellationToken); // 'I' = idle

            // Issue #915: this connection's LISTEN/NOTIFY handle. Its pump writes each queued notification as a
            // NotificationResponse whenever no protocol message is being handled, so an idle LISTENer learns of a
            // NOTIFY without polling and a notification never lands in the middle of a response.
            var notifications = session.DatabaseInstance.Notifications.Attach(session.SessionId);
            using var notificationStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var notificationPump = PumpNotificationsAsync(notifications, writer, notificationStop.Token);
            try
            {
                // Main message loop
                while (!cancellationToken.IsCancellationRequested)
                {
                    var message = await reader.ReadMessageAsync(cancellationToken);
                    if (message == null)
                    {
                        break; // Connection closed
                    }

                    // One message's whole handling owns the writer (issue #915): the notification pump takes it
                    // between messages only.
                    await writer.RunExclusiveAsync(
                        () => ProcessMessageAsync(message, session, transaction, writer, cancellationToken),
                        cancellationToken);
                }
            }
            finally
            {
                await notificationStop.CancelAsync();
                try
                {
                    await notificationPump;
                }
                catch (Exception)
                {
                    // The pump ends with the connection; its outcome is not this handler's to report.
                }

                notifications.Dispose();
            }
        }
        catch (Exception ex) when (IsConnectionLost(ex))
        {
            // An ordinary client disconnect — a TCP reset (WSAECONNRESET / error 10053), a peer that
            // vanished mid-message, or the socket closed under an in-flight write — is not a server
            // fault. There is nobody left to answer, so report it without a stack trace and do not
            // count it as a failed request (session 60's finding (b)).
            // The exception is deliberately not attached: a client abort is reported as a disconnect, not as an
            // error, and BinaryProtocolDisconnectTests pins that no log entry carries a SocketException/IOException.
            _logger.LogInformation("Binary protocol client {ClientAddress} disconnected", clientAddress);
        }
        catch (Exception ex)
        {
            _metricsCollector.RecordFailedRequest("binary/connection", "CONNECTION_ERROR");
            _logger.LogError(ex, "Binary protocol error for client {ClientAddress}", clientAddress);
        }
        finally
        {
            await EndTransactionOnCloseAsync(transaction);
            await RemoveSessionOnCloseAsync(session);
            _metricsCollector.RecordConnectionClosed("binary");
            try
            {
                if (tlsStream is not null)
                {
                    await tlsStream.DisposeAsync();
                }
                else if (networkStream is not null)
                {
                    await networkStream.DisposeAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The peer may have reset the transport during shutdown; cleanup has nothing left to do.
            }

            client.Close();
            _logger.LogInformation("Binary protocol connection closed for {ClientAddress}", clientAddress);
        }
    }

    /// <summary>
    /// Removes the session this connection created when it closes (issue #925). A closed PostgreSQL client's
    /// session used to stay in <see cref="SessionManager"/> until <c>SessionReaperService</c> expired it 30 minutes
    /// later, still counting against the tenant's active-session quota, so a server with the default quota of 100
    /// connections refused every login from the 101st connection on. The WebSocket, REST and gRPC paths already
    /// removed their session on disconnect; this closes the gap for the PostgreSQL wire.
    /// </summary>
    private async Task RemoveSessionOnCloseAsync(ClientSession? session)
    {
        if (session is null)
        {
            return;
        }

        try
        {
            await _sessionManager.RemoveSessionAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The connection is gone; a removal failure must not skip the rest of the cleanup or escape the
            // handler's finally block.
            _logger.LogWarning(
                ex,
                "Removing the session of a closed binary protocol connection {SessionId} failed",
                LogText.OneLine(session.SessionId));
        }
    }

    /// <summary>
    /// Writes this connection's queued NOTIFY deliveries to the wire while it is idle (issue #915): each is a
    /// NotificationResponse. The pump takes the writer for one message at a time through
    /// <see cref="BinaryProtocolWriter.RunExclusiveAsync"/>, and the message loop holds the writer for the whole of a
    /// protocol message, so a notification is delivered between responses — never inside one, never inside a row
    /// stream.
    /// </summary>
    private static async Task PumpNotificationsAsync(
        SessionNotifications notifications,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var notification in notifications.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await writer.RunExclusiveAsync(
                    () => writer.WriteNotificationResponseAsync(
                        notification.ProcessId, notification.Channel, notification.Payload, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
        {
            // The connection ended: there is nothing left to deliver to.
        }
    }

    /// <summary>
    /// Returns true when the exception is the client's transport failing, i.e. the peer went away.
    /// A <see cref="NetworkStream"/> reports a socket failure as an <see cref="IOException"/> that wraps
    /// the <see cref="SocketException"/> (or carries the Winsock error in its HResult), a peer that
    /// closed mid-message as <see cref="EndOfStreamException"/>, and a socket closed under an operation
    /// as <see cref="ObjectDisposedException"/>; a cancelled connection surfaces as
    /// <see cref="OperationCanceledException"/>. Nothing else is treated as a disconnect, so a genuine
    /// server-side failure (including a storage <see cref="IOException"/>) still logs loudly.
    /// </summary>
    /// <param name="exception">Exception raised while serving a connection.</param>
    /// <returns>True when the peer is gone and there is nothing left to report or answer.</returns>
    private static bool IsClientDisconnect(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException socket when IsPeerGone(socket.SocketErrorCode):
                    return true;
                case OperationCanceledException:
                case ObjectDisposedException:
                    return true;
                case IOException io when IsPeerGone(io.HResult):
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Connection-level variant of <see cref="IsClientDisconnect"/>: a peer that closes the socket in the
    /// middle of a protocol message makes the next <c>ReadExactly</c> throw <see cref="EndOfStreamException"/>,
    /// which is a disconnect for this handler but not inside query execution (where the same exception
    /// would mean a truncated data file and must be reported).
    /// </summary>
    /// <param name="exception">Exception raised while serving a connection.</param>
    /// <returns>True when the peer is gone.</returns>
    private static bool IsConnectionLost(Exception exception)
        => exception is EndOfStreamException || IsClientDisconnect(exception);

    /// <summary>Returns true for the socket error codes that mean "the client is gone".</summary>
    /// <param name="errorCode">Winsock error reported by <see cref="SocketException"/> or an I/O HResult.</param>
    /// <returns>True when the peer went away.</returns>
    private static bool IsPeerGone(SocketError errorCode) => errorCode is
        SocketError.ConnectionReset or      // 10054: an existing connection was forcibly closed
        SocketError.ConnectionAborted or    // 10053: the host software aborted an established connection
        SocketError.Shutdown or             // 10058: a send/receive request was issued after shutdown
        SocketError.NetworkReset or
        SocketError.NotConnected or
        SocketError.Disconnecting or
        SocketError.TimedOut;

    /// <summary>
    /// Returns true when an <see cref="IOException"/> carries a Winsock error code in its HResult
    /// (0x8007_0000 | error), which is how the socket layer reports failures that arrive wrapped.
    /// </summary>
    /// <param name="hResult">HResult of the I/O exception.</param>
    /// <returns>True when the wrapped Winsock code means the peer went away.</returns>
    private static bool IsPeerGone(int hResult)
        => hResult is unchecked((int)0x80072745)   // WSAECONNABORTED (10053)
            or unchecked((int)0x80072746)          // WSAECONNRESET (10054)
            or unchecked((int)0x8007274C);         // WSAETIMEDOUT (10060)

    /// <summary>
    /// Reads startup negotiation packets from the transport, upgrades the connection on a PostgreSQL
    /// <c>SSLRequest</c>, and refuses a plaintext protocol startup. Newer clients may probe
    /// <c>GSSENCRequest</c> first; it is declined with <c>N</c> before the required TLS negotiation.
    /// </summary>
    private async Task<(StartupMessage? Startup, SslStream? TlsStream, bool TlsRequired)> NegotiateStartupAsync(
        Stream transport, CancellationToken cancellationToken)
    {
        Stream stream = transport;
        SslStream? tlsStream = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var packet = await ReadStartupPacketAsync(stream, cancellationToken);
                if (packet is null)
                {
                    return (null, tlsStream, false); // Connection closed or invalid
                }

                var (protocolVersion, payload) = packet.Value;

                if (protocolVersion == ProtocolVersion3)
                {
                    if (tlsStream is null)
                    {
                        _logger.LogWarning("Binary protocol rejected a startup without TLS");
                        return (null, null, true);
                    }

                    return (await ParseStartupMessageAsync(protocolVersion, payload), tlsStream, false);
                }

                var negotiation = await HandleNegotiationPacketAsync(
                    transport, tlsStream, protocolVersion, payload, cancellationToken);
                if (negotiation.Terminate)
                {
                    return (null, negotiation.TlsStream, false);
                }

                if (negotiation.TlsStream is not null)
                {
                    tlsStream = negotiation.TlsStream;
                    stream = tlsStream;
                }
            }

            return (null, tlsStream, false);
        }
        catch
        {
            // The caller never receives a TLS stream when negotiation throws, so this method owns its cleanup.
            await DisposeTlsQuietlyAsync(tlsStream);
            throw;
        }
    }

    private async Task<(bool Terminate, SslStream? TlsStream)> HandleNegotiationPacketAsync(
        Stream transport,
        SslStream? currentTlsStream,
        int protocolVersion,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (protocolVersion == SslRequestCode)
        {
            if (currentTlsStream is not null || payload.Length != 4)
            {
                _logger.LogWarning("Invalid SSLRequest inside an established TLS connection");
                return (true, currentTlsStream);
            }

            var upgradedStream = await UpgradeToTlsAsync(transport, cancellationToken);
            return (upgradedStream is null, upgradedStream);
        }

        if (protocolVersion == GssEncRequestCode)
        {
            if (currentTlsStream is not null || payload.Length != 4)
            {
                return (true, currentTlsStream);
            }

            await transport.WriteAsync(new byte[] { (byte)'N' }, cancellationToken);
            await transport.FlushAsync(cancellationToken);
            return (false, currentTlsStream);
        }

        if (protocolVersion == CancelRequestCode)
        {
            using var cancelStream = new MemoryStream(payload, 4, payload.Length - 4);
            await HandleCancelRequestAsync(cancelStream);
            return (true, currentTlsStream);
        }

        _logger.LogWarning("Unsupported protocol version: {Version}", protocolVersion);
        return (true, currentTlsStream);
    }

    private async Task<SslStream?> UpgradeToTlsAsync(Stream transport, CancellationToken cancellationToken)
    {
        await transport.WriteAsync(new byte[] { (byte)'S' }, cancellationToken);
        await transport.FlushAsync(cancellationToken);

        var tlsStream = new SslStream(transport, leaveInnerStreamOpen: false);
        var peerClosedDuringHandshake = false;
        try
        {
            await tlsStream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _tlsOptions.ServerCertificate,
                    EnabledSslProtocols = _tlsOptions.EnabledProtocols,
                    ClientCertificateRequired = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                },
                cancellationToken);
        }
        catch (Exception ex) when (IsTlsHandshakePeerClose(ex))
        {
            peerClosedDuringHandshake = true;
        }
        catch
        {
            await DisposeTlsQuietlyAsync(tlsStream);
            throw;
        }

        if (peerClosedDuringHandshake)
        {
            _logger.LogInformation("Binary protocol client disconnected during TLS handshake");
            await DisposeTlsQuietlyAsync(tlsStream);
            return null;
        }

        return tlsStream;
    }

    private static async Task<StartupMessage> ParseStartupMessageAsync(int protocolVersion, byte[] payload)
    {
        var parameters = new Dictionary<string, string>();
        using var paramStream = new MemoryStream(payload, 4, payload.Length - 4);
        while (paramStream.Position < paramStream.Length)
        {
            var key = await ReadNullTerminatedStringAsync(paramStream);
            if (string.IsNullOrEmpty(key))
            {
                break;
            }

            var value = await ReadNullTerminatedStringAsync(paramStream);
            parameters[key] = value;
        }

        return new StartupMessage
        {
            ProtocolVersion = protocolVersion,
            Parameters = parameters,
            Database = parameters.GetValueOrDefault("database", "master"),
            User = parameters.GetValueOrDefault("user", AnonymousUser)
        };
    }

    /// <summary>
    /// Returns true when a TLS handshake failure is the peer closing or resetting the transport, rather than a
    /// server certificate or configuration failure.
    /// </summary>
    private static bool IsTlsHandshakePeerClose(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException or EndOfStreamException or SocketException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Disposes a TLS stream during failure handling without replacing the exception that caused the cleanup.
    /// </summary>
    private static async Task DisposeTlsQuietlyAsync(SslStream? tlsStream)
    {
        if (tlsStream is null)
        {
            return;
        }

        try
        {
            await tlsStream.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or AuthenticationException)
        {
            // The transport is already failing; cleanup must preserve the original failure.
        }
    }

    /// <summary>
    /// Reads one PostgreSQL startup packet (length-prefixed, no message type byte) with a bounded size.
    /// </summary>
    private static async Task<(int ProtocolVersion, byte[] Payload)?> ReadStartupPacketAsync(
        Stream stream, CancellationToken cancellationToken)
    {
        var lengthBuf = new byte[4];
        var bytesRead = await stream.ReadAsync(lengthBuf, cancellationToken);
        if (bytesRead == 0)
        {
            return null; // Connection closed
        }

        await stream.ReadExactlyAsync(lengthBuf.AsMemory(bytesRead, 4 - bytesRead), cancellationToken);
        var packetLength = BinaryPrimitives.ReadInt32BigEndian(lengthBuf);
        if (packetLength < 8 || packetLength > MaxStartupPacketLength)
        {
            return null;
        }

        var payload = new byte[packetLength - 4];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return (BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4)), payload);
    }

    /// <summary>
    /// Challenges for a password over the established TLS transport and creates the session.
    /// Database existence, user identity, and tenant authorization are checked only after authentication.
    /// </summary>
    private async Task<ClientSession?> AuthenticateAndCreateSessionAsync(
        StartupMessage startup,
        BinaryProtocolReader reader,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(startup.User))
            {
                await writer.WriteFatalErrorResponseAsync(
                    "28P01", "password authentication failed for user \"\"", cancellationToken);
                return null;
            }

            // Do not reveal whether the user or database exists before credentials are verified. The cleartext
            // fallback is only for legacy-hash accounts and only when explicitly enabled; SCRAM-capable users keep
            // SCRAM-SHA-256 even while the migration switch is on.
            AuthenticationResult authResult;
            var useCleartextFallback = _authService.AllowCleartextPasswordFallback &&
                _authService.GetScramCredential(startup.User) is null;
            if (useCleartextFallback)
            {
                await writer.WriteAuthenticationCleartextPasswordAsync(cancellationToken);

                var password = await ReadPasswordAsync(reader, writer, startup.User, cancellationToken);
                if (password is null)
                {
                    return null;
                }

                authResult = _authService.AuthenticateForBinaryProtocol(startup.User, password);
            }
            else
            {
                var scramResult = await AuthenticateBinaryScramAsync(startup, reader, writer, cancellationToken);
                if (scramResult is null)
                {
                    return null;
                }

                authResult = scramResult;
            }

            if (!authResult.IsAuthenticated)
            {
                _logger.LogWarning(
                    "Binary protocol authentication failed for user '{User}'",
                    LogText.OneLine(startup.User));
                await writer.WriteFatalErrorResponseAsync(
                    "28P01", $"password authentication failed for user \"{startup.User}\"", cancellationToken);
                return null;
            }

            // Validate database exists after authentication.
            if (!_databaseRegistry.DatabaseExists(startup.Database))
            {
                _logger.LogWarning("Connection rejected: database '{Database}' does not exist", startup.Database);
                await writer.WriteFatalErrorResponseAsync(
                    "3D000", $"database \"{startup.Database}\" does not exist", cancellationToken);
                return null;
            }

            var principal = _authService.CreatePrincipalForUser(startup.User);
            if (principal is null)
            {
                // Defensive: the credential check above succeeded for a configured user.
                await writer.WriteFatalErrorResponseAsync(
                    "28P01", $"password authentication failed for user \"{startup.User}\"", cancellationToken);
                return null;
            }

            var scopeDecision = _tenantAuthorizationPolicyService.AuthorizeDatabaseAccess(
                principal,
                startup.Database,
                DatabasePermission.Connect,
                protocol: "Binary",
                operation: "Startup");

            if (!scopeDecision.IsAllowed)
            {
                _logger.LogWarning(
                    "Tenant authorization denied for user '{User}' on database '{Database}': {Code}",
                    startup.User, startup.Database, scopeDecision.Code);
                await writer.WriteFatalErrorResponseAsync(
                    "42501", $"permission denied for database \"{startup.Database}\"", cancellationToken);
                return null;
            }

            // Enforce the opt-in database-grant rule at protocol level if available. A grantless role-governed
            // user keeps its configured role; a grant-scoped user needs a matching CONNECT grant.
            if (_databaseAuthorizationService is not null)
            {
                var tenantIdForGrants = principal.GetTenantId() ?? "default";
                var isGranted = await _databaseAuthorizationService.AuthorizeSessionOperationAsync(
                    tenantIdForGrants,
                    startup.Database,
                    startup.User,
                    DatabasePermission.Connect,
                    cancellationToken).ConfigureAwait(false);

                if (!isGranted)
                {
                    _logger.LogWarning(
                        "Binary grants enforcement denied CONNECT for user '{User}' on database '{Database}' (protocol=Binary)",
                        startup.User,
                        startup.Database);
                    await writer.WriteFatalErrorResponseAsync(
                        "42501", $"permission denied for database \"{startup.Database}\"", cancellationToken);
                    return null;
                }
            }

            SqlDialectKind? requestedDialect;
            try
            {
                requestedDialect = SessionDialectSelection.FromStartupParameters(startup.Parameters);
            }
            catch (ArgumentException ex)
            {
                await writer.WriteFatalErrorResponseAsync("42601", ex.Message, cancellationToken);
                return null;
            }

            var session = await _sessionManager.CreateSessionAsync(
                startup.Database,
                startup.User,
                "binary-client",
                authResult.Role,
                tenantId: principal.GetTenantId() ?? "default",
                principal: principal,
                cancellationToken: cancellationToken,
                dialect: requestedDialect);

            // Send authentication success
            await writer.WriteAuthenticationOkAsync(cancellationToken);

            // Send parameter status messages (PostgreSQL-compatible set expected by GUI tools)
            var applicationName = startup.Parameters.GetValueOrDefault("application_name", "");
            var clientEncoding = startup.Parameters.GetValueOrDefault("client_encoding", "UTF8");

            await writer.WriteParameterStatusAsync("server_version", "16.0", cancellationToken);
            await writer.WriteParameterStatusAsync("server_version_num", "160000", cancellationToken);
            await writer.WriteParameterStatusAsync("server_encoding", "UTF8", cancellationToken);
            await writer.WriteParameterStatusAsync("client_encoding", clientEncoding, cancellationToken);
            await writer.WriteParameterStatusAsync("application_name", applicationName, cancellationToken);
            await writer.WriteParameterStatusAsync("session_authorization", startup.User, cancellationToken);
            await writer.WriteParameterStatusAsync("is_superuser", session.Role == DatabaseRole.Admin ? "on" : "off", cancellationToken);
            await writer.WriteParameterStatusAsync("standard_conforming_strings", "on", cancellationToken);
            await writer.WriteParameterStatusAsync("DateStyle", "ISO, MDY", cancellationToken);
            await writer.WriteParameterStatusAsync("TimeZone", "UTC", cancellationToken);
            await writer.WriteParameterStatusAsync("integer_datetimes", "on", cancellationToken);

            // Send backend key data (for cancel requests)
            await writer.WriteBackendKeyDataAsync(session.SessionId.GetHashCode(), 0, cancellationToken);

            return session;
        }
        catch (Exception ex) when (IsConnectionLost(ex))
        {
            // The client left while the server was authenticating or writing the startup response
            // (the reported case: TCP error 10053 during the parameter-status burst). That is not an
            // authentication failure — the peer is gone, so log an information line without a stack
            // trace instead of the misleading "Authentication failed for user …" error. The exception
            // is deliberately not attached: BinaryProtocolDisconnectTests pins that no log entry
            // carries a SocketException/IOException.
            _logger.LogInformation(
                "Binary protocol client for user '{User}' disconnected during startup",
                startup.User);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex,
                "Binary connect denied by database grants for user '{User}' on database '{Database}'",
                startup.User,
                startup.Database);

            await writer.WriteFatalErrorResponseAsync(
                "42501",
                $"permission denied for database \"{startup.Database}\"",
                cancellationToken);
            return null;
        }
        catch (TenantQuotaExceededException ex)
        {
            // Issue #925: a tenant at its active-session quota is a refused connection, not a failed login.
            // Answering 53300 (too_many_connections) with the PostgreSQL text tells the client why, instead of the
            // 08006 "connection failure" that made the log read "Authentication failed for user …".
            _logger.LogWarning(
                ex,
                "Binary protocol connection refused for user '{User}': {Code} — {Message}",
                LogText.OneLine(startup.User),
                ex.Code,
                ex.Message);
            await writer.WriteFatalErrorResponseAsync(
                "53300", "sorry, too many clients already", cancellationToken);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Authentication failed for user {User}", startup.User);
            await writer.WriteFatalErrorResponseAsync("08006", "connection failure", cancellationToken);
            return null;
        }
    }

    /// <summary>
    /// Runs the server side of a SCRAM-SHA-256 exchange (RFC 5802 / RFC 7677) over the already-established TLS
    /// stream. Unknown or legacy-only users still receive a syntactically complete exchange using a random dummy
    /// verifier so the wire flow does not reveal account existence.
    /// </summary>
    private async Task<AuthenticationResult?> AuthenticateBinaryScramAsync(
        StartupMessage startup,
        BinaryProtocolReader reader,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        var configuredCredential = _authService.GetScramCredential(startup.User);
        var credentialAvailable = configuredCredential is not null;
        var scramCredential = configuredCredential ?? ScramSha256.CreateDummyCredential();

        await writer.WriteAuthenticationSaslAsync([ScramSha256.Mechanism], cancellationToken);

        var clientFirstMessage = await ReadSaslMessageAsync(
            reader, writer, startup.User, "expected SASL initial response", ReadSaslInitialResponse, cancellationToken);
        if (clientFirstMessage is null)
        {
            return null;
        }

        if (!ScramSha256.TryParseClientFirstMessage(clientFirstMessage, out var clientFirst, out var clientFirstError))
        {
            await RejectMalformedScramAsync(writer, startup.User, clientFirstError, cancellationToken);
            return null;
        }

        var serverNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        var combinedNonce = clientFirst.Nonce + serverNonce;
        var serverFirstMessage = string.Create(
            CultureInfo.InvariantCulture,
            $"r={combinedNonce},s={Convert.ToBase64String(scramCredential.Salt)},i={scramCredential.Iterations}");
        await writer.WriteAuthenticationSaslContinueAsync(serverFirstMessage, cancellationToken);

        var clientFinalMessage = await ReadSaslMessageAsync(
            reader, writer, startup.User, "expected SASL response", ReadSaslResponse, cancellationToken);
        if (clientFinalMessage is null)
        {
            return null;
        }

        if (!ScramSha256.TryParseClientFinalMessage(clientFinalMessage, out var clientFinal, out var clientFinalError))
        {
            await RejectMalformedScramAsync(writer, startup.User, clientFinalError, cancellationToken);
            return null;
        }

        var expectedChannelBinding = Convert.ToBase64String(Encoding.ASCII.GetBytes(clientFirst.Gs2Header));
        if (!FixedTimeEqualsAscii(clientFinal.ChannelBinding, expectedChannelBinding) ||
            !FixedTimeEqualsUtf8(clientFinal.Nonce, combinedNonce))
        {
            await RejectMalformedScramAsync(writer, startup.User, "SCRAM channel binding or nonce mismatch", cancellationToken);
            return null;
        }

        var authMessage = string.Concat(clientFirst.ClientFirstBare, ",", serverFirstMessage, ",", clientFinal.WithoutProof);
        byte[] serverSignature = [];
        var proofVerified = credentialAvailable &&
            ScramSha256.VerifyClientProof(scramCredential, authMessage, clientFinal.Proof, out serverSignature);
        var authResult = _authService.AuthenticateForBinaryProtocolScram(startup.User, proofVerified);
        if (!authResult.IsAuthenticated)
        {
            return authResult;
        }

        await writer.WriteAuthenticationSaslFinalAsync(
            $"v={Convert.ToBase64String(serverSignature)}", cancellationToken);
        return authResult;
    }

    private async Task<string?> ReadSaslMessageAsync(
        BinaryProtocolReader reader,
        BinaryProtocolWriter writer,
        string user,
        string protocolErrorMessage,
        Func<ProtocolMessage?, string> parse,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = await reader.ReadMessageAsync(MaxSaslMessageLength, cancellationToken);
            return message is null ? null : parse(message);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(
                ex,
                "Binary protocol client sent an invalid SASL message for user '{User}'",
                LogText.OneLine(user));
            await writer.WriteFatalErrorResponseAsync(ProtocolViolationState, protocolErrorMessage, cancellationToken);
            return null;
        }
    }

    private async Task RejectMalformedScramAsync(
        BinaryProtocolWriter writer,
        string user,
        string reason,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Binary protocol client sent a malformed SCRAM message for user '{User}': {Reason}",
            LogText.OneLine(user),
            reason);
        await writer.WriteFatalErrorResponseAsync(
            ProtocolViolationState, "malformed SCRAM authentication message", cancellationToken);
    }

    private static string ReadSaslInitialResponse(ProtocolMessage? message)
    {
        if (message is null || message.Type != (byte)'p' ||
            message.Payload.Length < 5 || message.Payload.Length > MaxSaslMessageLength)
        {
            throw new InvalidDataException("Expected a PostgreSQL SASLInitialResponse message.");
        }

        var mechanismEnd = Array.IndexOf(message.Payload, (byte)0);
        if (mechanismEnd is < 1 or > SaslMechanismNameMaxLength)
        {
            throw new InvalidDataException("Malformed SASL mechanism name.");
        }

        ValidateSaslMechanism(Encoding.ASCII.GetString(message.Payload, 0, mechanismEnd));

        if (mechanismEnd + 5 > message.Payload.Length)
        {
            throw new InvalidDataException("Malformed SASLInitialResponse length.");
        }

        var responseLength = BinaryPrimitives.ReadInt32BigEndian(message.Payload.AsSpan(mechanismEnd + 1, 4));
        var responseOffset = mechanismEnd + 5;
        if (responseLength < 1 || responseLength > MaxSaslMessageLength - responseOffset ||
            responseOffset + responseLength != message.Payload.Length)
        {
            throw new InvalidDataException("Invalid SASLInitialResponse payload length.");
        }

        return Encoding.UTF8.GetString(message.Payload, responseOffset, responseLength);
    }

    private static string ReadSaslResponse(ProtocolMessage? message)
    {
        if (message is null || message.Type != (byte)'p' ||
            message.Payload.Length is < 1 or > MaxSaslMessageLength)
        {
            throw new InvalidDataException("Expected a PostgreSQL SASLResponse message.");
        }

        return Encoding.UTF8.GetString(message.Payload);
    }

    private static void ValidateSaslMechanism(string mechanism)
    {
        if (!mechanism.Equals(ScramSha256.Mechanism, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Unsupported SASL authentication mechanism.");
        }
    }

    private static bool FixedTimeEqualsAscii(string left, string right)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    private static bool FixedTimeEqualsUtf8(string left, string right)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    /// <summary>
    /// Reads the one PasswordMessage the server accepts before authentication, with a strict allocation bound
    /// so an unauthenticated client cannot make the listener allocate an arbitrary payload.
    /// </summary>
    private async Task<string?> ReadPasswordAsync(
        BinaryProtocolReader reader,
        BinaryProtocolWriter writer,
        string user,
        CancellationToken cancellationToken)
    {
        try
        {
            var passwordMessage = await reader.ReadMessageAsync(MaxPasswordMessageLength, cancellationToken);
            return passwordMessage is null ? null : ReadPassword(passwordMessage);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(
                ex,
                "Binary protocol client sent an invalid password message for user '{User}'",
                LogText.OneLine(user));
            await writer.WriteFatalErrorResponseAsync(ProtocolViolationState, "expected password message", cancellationToken);
            return null;
        }
    }

    /// <summary>
    /// Reads a PostgreSQL PasswordMessage: a single bounded, null-terminated password string.
    /// </summary>
    private static string ReadPassword(ProtocolMessage message)
    {
        if (message.Type != (byte)'p' || message.Payload.Length is < 1 or > MaxPasswordMessageLength)
        {
            throw new InvalidDataException("Expected a PostgreSQL PasswordMessage.");
        }

        var terminator = Array.IndexOf(message.Payload, (byte)0);
        if (terminator != message.Payload.Length - 1)
        {
            throw new InvalidDataException("Malformed PostgreSQL PasswordMessage.");
        }

        return Encoding.UTF8.GetString(message.Payload, 0, terminator);
    }

    /// <summary>
    /// Processes a protocol message.
    /// </summary>
    private async Task ProcessMessageAsync(
        ProtocolMessage message,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        var messageName = GetMessageName((char)message.Type);
        _metricsCollector.RecordProtocolMessage("binary", messageName);

        // After an error in the extended protocol, PostgreSQL discards the messages up to Sync.
        var extended = message.Type is (byte)'P' or (byte)'B' or (byte)'E' or (byte)'C' or (byte)'D';
        if (extended && transaction.DiscardUntilSync)
        {
            return;
        }

        writer.ErrorSent = false;
        try
        {
            switch (message.Type)
            {
                case (byte)'Q': // Query
                    await HandleQueryAsync(message, session, transaction, writer, cancellationToken);
                    break;

                case (byte)'P': // Parse
                    await HandleParseAsync(message, session, writer, cancellationToken);
                    break;

                case (byte)'B': // Bind
                    await HandleBindAsync(message, session, writer, cancellationToken);
                    break;

                case (byte)'E': // Execute
                    await HandleExecuteAsync(message, session, transaction, writer, cancellationToken);
                    break;

                case (byte)'C': // Close
                    await HandleCloseAsync(message, session, writer, cancellationToken);
                    break;

                case (byte)'D': // Describe
                    await HandleDescribeAsync(message, session, transaction, writer, cancellationToken);
                    break;

                case (byte)'S': // Sync
                    await HandleSyncAsync(transaction, writer, cancellationToken);
                    break;

                case (byte)'X': // Terminate
                    return; // Close connection

                default:
                    _metricsCollector.RecordProtocolMessage("binary", "Unknown", isError: true);
                    _metricsCollector.RecordFailedRequest("binary/unknown", "PROTOCOL_ERROR");
                    _logger.LogWarning("Unknown message type: {Type}", (char)message.Type);
                    await writer.WriteErrorResponseAsync(ProtocolViolationState, "protocol error", cancellationToken);
                    break;
            }
        }
        catch (Exception ex)
        {
            _metricsCollector.RecordProtocolMessage("binary", messageName, isError: true);
            _metricsCollector.RecordFailedRequest($"binary/{messageName}", "INTERNAL_ERROR");
            _logger.LogError(ex, "Error processing message type {Type}", (char)message.Type);
            await writer.WriteErrorResponseAsync("XX000", "internal error", cancellationToken);

            // A simple query always ends in ReadyForQuery, an error included; without it the client waits for ever.
            if (message.Type == (byte)'Q')
            {
                transaction.MarkFailed();
                await EndImplicitTransactionAsync(transaction, writer, cancellationToken);
                await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
            }
        }

        if (extended && writer.ErrorSent)
        {
            transaction.DiscardUntilSync = true;
            transaction.MarkFailed();
        }
    }

    /// <summary>
    /// Handles Sync: ends the implicit transaction of the Executes before it (committing it, or rolling it back when
    /// one failed), stops discarding messages after an error, and reports the transaction status.
    /// </summary>
    private async Task HandleSyncAsync(PgWireTransaction transaction, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        transaction.DiscardUntilSync = false;
        await EndImplicitTransactionAsync(transaction, writer, cancellationToken);
        await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
    }

    /// <summary>Ends an implicit transaction, writing an error when its commit fails.</summary>
    private async Task EndImplicitTransactionAsync(PgWireTransaction transaction, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.EndImplicitAsync(cancellationToken);
        }
        catch (Exception ex) when (!IsClientDisconnect(ex))
        {
            _logger.LogError(ex, "Ending the implicit transaction failed");
            await writer.WriteErrorResponseAsync("40000", ex.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Rolls back the transaction a closing connection leaves open, releasing the database for other sessions, and
    /// frees the session's advisory locks (issue #914) — session-scoped ones included: a client cannot hold a lock
    /// that outlives its connection. Only what this connection's session owns is rolled back.
    /// </summary>
    private async Task EndTransactionOnCloseAsync(PgWireTransaction? transaction)
    {
        if (transaction is null)
        {
            return;
        }

        try
        {
            _ = await transaction.EndAsync(commit: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rolling back the open transaction of a closed binary protocol connection failed");
        }
        finally
        {
            transaction.ReleaseAdvisoryLocks();
        }
    }

    /// <summary>
    /// Runs a transaction-control statement (BEGIN, COMMIT, ROLLBACK) for the connection and writes its
    /// CommandComplete, or the error for one the server does not support or a failed transaction refuses.
    /// </summary>
    /// <returns><c>true</c> when the statement completed.</returns>
    private static async Task<bool> RunTransactionCommandAsync(
        PgTransactionCommand command, string sql, PgWireTransaction transaction, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        switch (command)
        {
            case PgTransactionCommand.Begin when transaction.Failed:
                await writer.WriteErrorResponseAsync("25P02", AbortedTransactionMessage, cancellationToken);
                return false;

            case PgTransactionCommand.Begin:
                transaction.BeginExplicit();
                transaction.Settings.BeginTransaction(sql);
                await writer.WriteCommandCompleteAsync("BEGIN", cancellationToken);
                return true;

            case PgTransactionCommand.Commit:
                // A failed transaction is rolled back, and says so.
                var failed = transaction.Failed;
                _ = await transaction.EndAsync(commit: true, cancellationToken);
                await writer.WriteCommandCompleteAsync(failed ? RollbackCommand : "COMMIT", cancellationToken);
                return true;

            case PgTransactionCommand.Rollback:
                _ = await transaction.EndAsync(commit: false, cancellationToken);
                await writer.WriteCommandCompleteAsync(RollbackCommand, cancellationToken);
                return true;

            default:
                await writer.WriteErrorResponseAsync("0A000", "savepoints are not supported", cancellationToken);
                return false;
        }
    }

    private const string AbortedTransactionMessage =
        "current transaction is aborted, commands ignored until end of transaction block";

    /// <summary>
    /// The SQLSTATE for a statement's failure (issue #980): <see cref="PgSqlState"/> maps a duplicate key, a NOT NULL,
    /// CHECK or foreign-key violation, a missing table, the busy/locked gate and the write conflict — 42601 is left
    /// for a genuine syntax error.
    /// </summary>
    private static string ErrorCode(Exception exception) => PgSqlState.From(exception);

    /// <summary>
    /// Handles a simple query message.
    /// </summary>
    private async Task HandleQueryAsync(
        ProtocolMessage message,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        var queryText = Encoding.UTF8.GetString(message.Payload).TrimEnd('\0');

        _logger.LogInformation("Executing query: {Query}", queryText);

        // Enforce per-tenant request rate/batch quota
        if (_tenantQuotaEnforcementService is not null)
        {
            try
            {
                await _tenantQuotaEnforcementService
                    .EnsureRequestQuotaAsync(session.TenantId, "binary/query", cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TenantQuotaExceededException ex)
            {
                await writer.WriteErrorResponseAsync("53400", ex.Message, cancellationToken);
                transaction.MarkFailed();
                await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
                return;
            }
        }

        // Each statement of the text gets its own result and CommandComplete, as in PostgreSQL; an error ends the
        // query, the statements after it unrun, and one ReadyForQuery closes it either way.
        var statements = SqlStatementSplitter.Split(queryText);
        if (statements.Count == 0)
        {
            await writer.WriteEmptyQueryResponseAsync(cancellationToken);
            await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
            return;
        }

        // Authorize the whole simple-query message before any statement runs, so an allowed earlier statement or
        // sequence function cannot leave a side effect when a later statement in the same batch is denied.
        var authorizedStatements = new List<string>(statements.Count);
        foreach (var statement in statements)
        {
            var rewritten = PgWireCasts.Rewrite(statement);
            if (!await AuthorizeStatementAsync(session, rewritten, "SimpleQuery", writer, cancellationToken))
            {
                transaction.MarkFailed();
                await EndImplicitTransactionAsync(transaction, writer, cancellationToken);
                await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
                return;
            }

            authorizedStatements.Add(rewritten);
        }

        // A simple query may change what a described portal's SELECT would read; its kept rows go after authorization.
        if (_preparedStatements.TryGetValue(session.SessionId.GetHashCode(), out var prepared))
        {
            ForgetDescribedRows(prepared);
        }

        // Several statements run in one implicit transaction, as in PostgreSQL: an error rolls back the ones before it.
        foreach (var statement in authorizedStatements)
        {
            if (authorizedStatements.Count > 1)
            {
                transaction.BeginImplicit();
            }

            var outcome = await ExecuteSimpleStatementAsync(statement, session, transaction, writer, cancellationToken);
            if (outcome == StatementOutcome.Disconnected)
            {
                return;
            }

            if (outcome == StatementOutcome.Failed)
            {
                transaction.MarkFailed();
                break;
            }
        }

        await EndImplicitTransactionAsync(transaction, writer, cancellationToken);
        await writer.WriteReadyForQueryAsync(transaction.Status, cancellationToken);
    }

    /// <summary>
    /// Sends the notice a dropped row-locking clause earns (issue #912), when the session's <c>client_min_messages</c>
    /// lets a NOTICE through: <c>notice</c> or below, the default included. One notice per statement, however many
    /// clauses it carried; a statement without one sends nothing — and nothing is sent on a multi-writer database,
    /// where the clause is not dropped but applied to the rows (requirement R-CW, R6).
    /// </summary>
    private static async Task WriteLockingNoticeAsync(
        ClientSession session,
        PgWireSql.PgRewriteOutcome rewrite,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        if (!rewrite.DroppedLockingClause || !transaction.Settings.NoticesEnabled ||
            (session.DatabaseInstance.IsMultiWriter && rewrite.LocksRows))
        {
            return;
        }

        if (PgWireSql.LockingNoticeText(rewrite) is { } notice)
        {
            await writer.WriteNoticeResponseAsync(notice, cancellationToken);
        }
    }

    /// <summary>How a <c>FOR UPDATE</c> statement treats a row another session holds (requirement R-CW, R6).</summary>
    private enum RowLockMode
    {
        /// <summary>Plain <c>FOR UPDATE</c>: wait (bounded) for the holder.</summary>
        Wait,

        /// <summary><c>NOWAIT</c>: answer SQLSTATE 55P03 instead of waiting.</summary>
        NoWait,

        /// <summary><c>SKIP LOCKED</c>: leave the row out of the result.</summary>
        SkipLocked,
    }

    /// <summary>
    /// Applies a row-locking clause on a multi-writer database (requirement R-CW, R6): the rows the statement selected
    /// are claimed for the session — <c>SKIP LOCKED</c> drops the rows another session holds, <c>NOWAIT</c> raises
    /// SQLSTATE 55P03, a plain <c>FOR UPDATE</c> waits (bounded, like the single-writer gate) for the holder. On the
    /// single-writer engine the clause was dropped with the issue #912 notice and the statement runs under the gate, so
    /// this is a no-op there.
    /// </summary>
    /// <param name="session">The session claiming the rows.</param>
    /// <param name="statement">The statement (for its table).</param>
    /// <param name="rewrite">What the PostgreSQL rewrite dropped (the locking clauses).</param>
    /// <param name="result">The rows the query returned.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="claimBudget">
    /// How many rows the statement needs — <c>OFFSET + LIMIT</c> when its limit is applied after the locks (issue #917):
    /// PostgreSQL locks the rows it scans up to that point and leaves the rest of the table to the other sessions, so a
    /// worker asking for one row does not claim every row of the table. -1 claims every row the statement selected.
    /// </param>
    /// <returns>The rows the session locked, in the statement's order.</returns>
    private static async Task<List<Dictionary<string, object>>> ApplyRowLocksAsync(
        ClientSession session,
        string statement,
        PgWireSql.PgRewriteOutcome rewrite,
        List<Dictionary<string, object>> result,
        CancellationToken cancellationToken,
        int claimBudget = -1)
    {
        if (!rewrite.LocksRows || !session.DatabaseInstance.IsMultiWriter || result.Count == 0)
        {
            return result;
        }

        var tableName = ExtractSelectTable(statement);
        if (tableName is null || !session.DatabaseInstance.Database.TryGetTable(tableName, out var table) ||
            table.PrimaryKeyIndex < 0 || table.PrimaryKeyIndex >= table.Columns.Count)
        {
            return result;
        }

        var keyColumn = table.Columns[table.PrimaryKeyIndex];
        var locks = session.DatabaseInstance.RowLocks;
        var remember = session.HasActiveTransaction;
        var mode = RowLockModeOf(rewrite);
        List<Dictionary<string, object>> locked = [];

        foreach (var row in result)
        {
            var key = RowKeyOf(row, keyColumn);
            if (key is null)
            {
                locked.Add(row);
                continue;
            }

            bool claimed;
            switch (mode)
            {
                case RowLockMode.SkipLocked:
                    claimed = locks.TryClaim(session.SessionId, tableName, key, remember);
                    break;

                case RowLockMode.NoWait:
                    if (!locks.TryClaim(session.SessionId, tableName, key, remember))
                    {
                        throw new PgRowLockedException(tableName, key);
                    }

                    claimed = true;
                    break;

                default:
                    if (!await locks.WaitAsync(session.SessionId, tableName, key, remember, PgWireTransaction.GateTimeout, cancellationToken)
                            .ConfigureAwait(false))
                    {
                        throw new PgRowLockedException(tableName, key);
                    }

                    claimed = true;
                    break;
            }

            if (claimed)
            {
                locked.Add(row);
                if (claimBudget >= 0 && locked.Count >= claimBudget)
                {
                    break;   // the statement has every row it will return: the rest of the table stays free
                }
            }
        }

        return locked;
    }

    /// <summary>
    /// Whether a statement's top-level <c>LIMIT</c>/<c>OFFSET</c> has to wait until the row locks are applied (issue
    /// #917, the reporter's finding 2): on a multi-writer database a <c>SKIP LOCKED</c> statement scans its rows and
    /// skips the ones another session holds, and only then does the LIMIT cut the result. Applying the engine's LIMIT
    /// first and the lock filter afterwards answered no row where PostgreSQL answered the next unlocked ones.
    /// </summary>
    /// <param name="session">The session running the statement.</param>
    /// <param name="rewrite">What the PostgreSQL rewrite dropped (its locking clauses).</param>
    /// <param name="sql">The rewritten statement.</param>
    /// <param name="parameters">
    /// The portal's bound parameters: a bound <c>LIMIT $1</c> (the reporter's follow-up — batch sizes are usually
    /// parameters) takes its number from them.
    /// </param>
    /// <param name="unlimitedSql">The statement without its LIMIT/OFFSET clause.</param>
    /// <param name="limit">The limit to apply after the locks, or -1.</param>
    /// <param name="offset">The offset to apply after the locks.</param>
    /// <returns><see langword="true"/> when the LIMIT was taken off and must be re-applied afterwards.</returns>
    private static bool SkipLockedLimitToApplyLater(
        ClientSession session,
        PgWireSql.PgRewriteOutcome rewrite,
        string sql,
        IReadOnlyDictionary<string, object?>? parameters,
        out string unlimitedSql,
        out int limit,
        out int offset)
    {
        unlimitedSql = sql;
        limit = -1;
        offset = 0;
        if (!session.DatabaseInstance.IsMultiWriter || !PgWireSql.IsSkipLocked(rewrite) ||
            !PgWireSql.TryDetachLimitOffset(sql, out var detachedSql, out var detached) ||
            !detached.TryResolve(parameters, out limit, out offset))
        {
            limit = -1;
            offset = 0;
            return false;
        }

        unlimitedSql = detachedSql;
        return true;
    }

    /// <summary>
    /// How many rows a statement with a detached limit needs locked: <c>OFFSET + LIMIT</c> when the limit is applied
    /// after the locks, or -1 (every row the query selected) when it is not.
    /// </summary>
    /// <param name="detachLimit">Whether the statement's limit is applied after the locks.</param>
    /// <param name="limit">The limit, or -1 when the statement has none.</param>
    /// <param name="offset">The offset.</param>
    /// <returns>The claim budget for <see cref="ApplyRowLocksAsync"/>.</returns>
    private static int ClaimBudget(bool detachLimit, int limit, int offset) =>
        detachLimit && limit >= 0 ? limit + offset : -1;

    /// <summary>
    /// A statement to run and the parameters that go with it: a lifted <c>SKIP LOCKED</c> subquery takes the
    /// parameters of its own placeholders out of the statement, so the outer one's are renumbered (issue #917).
    /// </summary>
    private readonly record struct LiftedStatement(string Sql, Dictionary<string, object?>? Parameters);

    /// <summary>
    /// Where a <c>SKIP LOCKED</c> SELECT sits in a statement and what replaces it (issue #917): an
    /// <c>IN (SELECT …)</c> (replaced from the <c>IN</c> through its closing parenthesis) or the body of a CTE
    /// (<paramref name="Column"/> named, replaced inside its parentheses).
    /// </summary>
    private readonly record struct SkipLockedSpan(int Open, int Close, int ReplaceStart, int ReplaceEnd, string? Column);

    /// <summary>
    /// Lifts a write statement's <c>IN (SELECT … FOR UPDATE SKIP LOCKED)</c> or a <c>WITH</c> CTE body carrying the
    /// clause out of the statement and names the rows it chose (issue #917, the reporter's follow-up 2 and third
    /// pass). PostgreSQL runs that SELECT with the row locks, so the rows another session holds are skipped and the
    /// statement takes the next free ones; the engine's subquery does not skip, so a worker collided with the other
    /// session's write (<c>40001</c>) instead of taking the next rows — the result was safe (no job was claimed
    /// twice) but 60 jobs took 122 to 131 refused attempts on four workers.
    /// <para>
    /// The SELECT is run here, as its own locking SELECT — which claims the rows it returns and skips the ones another
    /// session holds — and the statement then names them: <c>id IN (1, 2)</c> (or <c>IN (NULL)</c> when none is free)
    /// for the subquery, and a CTE body of literal rows (<c>SELECT 1 AS id UNION ALL SELECT 2 AS id</c>) for the CTE
    /// form the reporter's queue sends. Only those shapes are lifted: a SELECT of more than one column, a
    /// <c>NOT IN</c>, a recursive CTE, a CTE body that is not a plain single-column SELECT, or a locking clause
    /// somewhere else in the statement keeps today's behaviour.
    /// </para>
    /// </summary>
    /// <param name="session">The session running the statement.</param>
    /// <param name="transaction">The session's transaction (for the row-level policy of the inner query).</param>
    /// <param name="database">The database.</param>
    /// <param name="clientSql">The statement as the client wrote it — the locking clause is still in it here.</param>
    /// <param name="rewrittenSql">The statement the engine would run: what this answers when nothing is lifted.</param>
    /// <param name="parameters">The portal's bound parameters, keyed by the placeholder's index as text, or <see langword="null"/> for a simple query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The statement to run — the engine's form of it, lifted when the shape allowed it — and the parameters that go with it.</returns>
    private LiftedStatement LiftSkipLockedSubquery(
        ClientSession session,
        PgWireTransaction transaction,
        SharpCoreDB.Interfaces.IDatabase database,
        string clientSql,
        string rewrittenSql,
        Dictionary<string, object?>? parameters,
        CancellationToken cancellationToken)
    {
        if (!session.DatabaseInstance.IsMultiWriter)
        {
            return new LiftedStatement(rewrittenSql, parameters);
        }

        if (TryFindSkipLockedSubquery(clientSql, out var inStart, out var open, out var close))
        {
            return LiftSkipLockedSelect(
                session, transaction, database, clientSql, rewrittenSql, parameters,
                new SkipLockedSpan(open, close, inStart, close + 1, Column: null), cancellationToken);
        }

        return TryFindSkipLockedCte(clientSql, out var bodyOpen, out var bodyClose, out var column)
            ? LiftSkipLockedSelect(
                session, transaction, database, clientSql, rewrittenSql, parameters,
                new SkipLockedSpan(bodyOpen, bodyClose, bodyOpen + 1, bodyClose, column), cancellationToken)
            : new LiftedStatement(rewrittenSql, parameters);
    }

    /// <summary>
    /// Runs the <c>SKIP LOCKED</c> SELECT of a statement — the <c>IN (SELECT …)</c> or the CTE body — with the
    /// parameters of its own placeholders, claims what it returns, and hands the chosen keys back to the statement in
    /// place of the SELECT: <c>IN (1, 2)</c> for the subquery form, literal rows of the CTE's column for the CTE form
    /// (issue #917). The placeholders the SELECT carried are gone from the lifted statement, so the rest are
    /// renumbered for the engine.
    /// </summary>
    private LiftedStatement LiftSkipLockedSelect(
        ClientSession session,
        PgWireTransaction transaction,
        SharpCoreDB.Interfaces.IDatabase database,
        string clientSql,
        string rewrittenSql,
        Dictionary<string, object?>? parameters,
        SkipLockedSpan span,
        CancellationToken cancellationToken)
    {
        var unchanged = new LiftedStatement(rewrittenSql, parameters);

        // Issue #917, the reporter's third pass: the SELECT's LIMIT is usually a parameter (`LIMIT $1`), and that
        // form was left alone so the workers collided (40001). It is run here with its *own* parameters — the
        // placeholders inside it keep their text order, so they are '0'..'k-1' of its own statement — and the ones
        // the outer statement keeps are renumbered to follow.
        var inner = clientSql[(span.Open + 1)..span.Close];
        var placeholders = PgWireSql.PlaceholderOffsets(clientSql);
        List<int> innerOrdinals = [];
        for (var i = 0; i < placeholders.Count; i++)
        {
            if (placeholders[i] > span.Open && placeholders[i] < span.Close)
            {
                innerOrdinals.Add(i);
            }
        }

        if (innerOrdinals.Count > 0 && parameters is null)
        {
            return unchanged;   // nothing bound to resolve them with
        }

        Dictionary<string, object?>? innerParameters = null;
        if (innerOrdinals.Count > 0)
        {
            innerParameters = [];
            for (var k = 0; k < innerOrdinals.Count; k++)
            {
                if (!parameters!.TryGetValue(innerOrdinals[k].ToString(CultureInfo.InvariantCulture), out var bound))
                {
                    return unchanged;   // a placeholder with no parameter: leave the statement alone
                }

                innerParameters[k.ToString(CultureInfo.InvariantCulture)] = bound;
            }
        }

        var innerSql = PgWireSql.RewriteWithOutcome(inner, out var innerRewrite);
        var detach = SkipLockedLimitToApplyLater(session, innerRewrite, innerSql, innerParameters, out var unlimited, out var limit, out var offset);
        var rows = QueryPortal(session, transaction, database, detach ? unlimited : innerSql, innerParameters ?? []);
        rows = ApplyRowLocksAsync(session, innerSql, innerRewrite, rows, cancellationToken, ClaimBudget(detach, limit, offset))
            .GetAwaiter().GetResult();
        if (detach)
        {
            rows = PgWireSql.Slice(rows, limit, offset);
        }

        List<string> literals = [];
        foreach (var row in rows)
        {
            if (row.Count != 1 || LiteralOf(row.Values.First()) is not { } literal)
            {
                return unchanged;   // not a single-column SELECT of literal values: leave the statement alone
            }

            literals.Add(literal);
        }

        string lifted;
        if (span.Column is { } column)
        {
            var body = literals.Count == 0
                ? $"SELECT NULL AS {column}"   // no free row: a NULL key matches nothing
                : string.Join(" UNION ALL ", literals.Select(literal => $"SELECT {literal} AS {column}"));
            lifted = clientSql[..span.ReplaceStart] + body + clientSql[span.ReplaceEnd..];
        }
        else
        {
            // The IN keeps its keyword for the literal list; the empty case replaces `IN (…)` whole, since `IN (NULL)`
            // matches nothing.
            lifted = literals.Count == 0
                ? clientSql[..span.ReplaceStart] + "IN (NULL)" + clientSql[span.ReplaceEnd..]
                : clientSql[..span.Open] + "(" + string.Join(", ", literals) + ")" + clientSql[span.ReplaceEnd..];
        }

        return new LiftedStatement(PgWireSql.RewriteWithOutcome(lifted, out _), RenumberParameters(placeholders, innerOrdinals, parameters));
    }

    /// <summary>
    /// The parameters of a lifted statement: the ones whose placeholder the statement still has, renumbered in text
    /// order (the engine binds a statement's <c>?</c> placeholders '0', '1' …) — the placeholders of the subquery that
    /// was lifted out are gone (issue #917).
    /// </summary>
    private static Dictionary<string, object?>? RenumberParameters(
        List<int> placeholders, List<int> liftedOut, Dictionary<string, object?>? parameters)
    {
        if (parameters is null)
        {
            return null;
        }

        Dictionary<string, object?> remaining = [];
        var next = 0;
        for (var i = 0; i < placeholders.Count; i++)
        {
            if (liftedOut.Contains(i))
            {
                continue;
            }

            if (parameters.TryGetValue(i.ToString(CultureInfo.InvariantCulture), out var bound))
            {
                remaining[next.ToString(CultureInfo.InvariantCulture)] = bound;
            }

            next++;
        }

        return remaining;
    }

    /// <summary>
    /// Finds the <c>[NOT] IN (SELECT … FOR UPDATE … SKIP LOCKED …)</c> construct of a statement: where the <c>IN</c>
    /// starts, and the parentheses around its subquery. Answers <see langword="false"/> for anything else.
    /// </summary>
    private static bool TryFindSkipLockedSubquery(string sql, out int inStart, out int open, out int close)
    {
        inStart = -1;
        open = -1;
        close = -1;
        PgWireSql.RewriteWithOutcome(sql, out var whole);
        if (!whole.LocksRows || !PgWireSql.IsSkipLocked(whole))
        {
            return false;
        }

        var tokens = PgWireSql.Significant(sql);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Is(sql, "IN") || i + 2 >= tokens.Count)
            {
                continue;
            }

            // NOT IN: the negation would have to be lifted with it.
            if (i > 0 && tokens[i - 1].Is(sql, "NOT"))
            {
                continue;
            }

            if (!(tokens[i + 1].Kind == PgTokenKind.Symbol && sql[tokens[i + 1].Start] == '(') ||
                !tokens[i + 2].Is(sql, "SELECT"))
            {
                continue;
            }

            var depth = 0;
            var end = -1;
            for (var j = i + 1; j < tokens.Count; j++)
            {
                if (tokens[j].Kind != PgTokenKind.Symbol)
                {
                    continue;
                }

                depth += sql[tokens[j].Start] switch { '(' => 1, ')' => -1, _ => 0 };
                if (depth == 0)
                {
                    end = j;
                    break;
                }
            }

            if (end < 0)
            {
                return false;
            }

            var inner = sql[(tokens[i + 1].Start + 1)..tokens[end].Start];
            PgWireSql.RewriteWithOutcome(inner, out var innerRewrite);
            if (PgWireSql.IsSkipLocked(innerRewrite))
            {
                inStart = tokens[i].Start;
                open = tokens[i + 1].Start;
                close = tokens[end].Start;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds a CTE whose body carries a <c>SKIP LOCKED</c> locking clause — <c>WITH due AS (SELECT id FROM jobs …
    /// FOR UPDATE SKIP LOCKED) UPDATE … FROM due</c> (issue #917, the reporter's third pass) — and the one column it
    /// yields. Answers <see langword="false"/> for a recursive CTE, a body that is not a plain single-column
    /// <c>SELECT</c>, or a <c>WITH</c> whose CTEs carry no locking clause.
    /// </summary>
    /// <param name="sql">The statement as the client wrote it.</param>
    /// <param name="open">The offset of the parenthesis that opens the CTE's query.</param>
    /// <param name="close">The offset of the parenthesis that closes it.</param>
    /// <param name="column">The CTE's column, as its column list or its single select item names it.</param>
    /// <returns><see langword="true"/> when such a CTE was found.</returns>
    private static bool TryFindSkipLockedCte(string sql, out int open, out int close, out string column)
    {
        open = -1;
        close = -1;
        column = string.Empty;

        var tokens = PgWireSql.Significant(sql);
        if (tokens.Count < 4 || !tokens[0].Is(sql, "WITH") || tokens[1].Is(sql, "RECURSIVE"))
        {
            return false;
        }

        var i = 1;
        while (i < tokens.Count)
        {
            if (tokens[i].Kind is not (PgTokenKind.Word or PgTokenKind.QuotedName))
            {
                return false;
            }

            i++;

            // An explicit column list: WITH due(id) AS (…).
            List<string>? cteColumns = null;
            if (i < tokens.Count && IsSymbolChar(sql, tokens[i], '('))
            {
                cteColumns = [];
                i++;
                while (i < tokens.Count && !IsSymbolChar(sql, tokens[i], ')'))
                {
                    if (tokens[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
                    {
                        cteColumns.Add(tokens[i].Text(sql));
                    }

                    i++;
                }

                if (i >= tokens.Count)
                {
                    return false;
                }

                i++;
            }

            if (i >= tokens.Count || !tokens[i].Is(sql, "AS"))
            {
                return false;
            }

            i++;
            if (i < tokens.Count && tokens[i].Is(sql, "NOT"))
            {
                i++;
            }

            if (i < tokens.Count && tokens[i].Is(sql, "MATERIALIZED"))
            {
                i++;
            }

            if (i >= tokens.Count || !IsSymbolChar(sql, tokens[i], '('))
            {
                return false;
            }

            var end = MatchingParenthesis(sql, tokens, i);
            if (end < 0)
            {
                return false;
            }

            var body = sql[(tokens[i].Start + 1)..tokens[end].Start];
            PgWireSql.RewriteWithOutcome(body, out var bodyRewrite);
            if (PgWireSql.IsSkipLocked(bodyRewrite))
            {
                if (SingleColumnName(body, cteColumns) is not { } name)
                {
                    return false;
                }

                open = tokens[i].Start;
                close = tokens[end].Start;
                column = name;
                return true;
            }

            i = end + 1;
            if (i < tokens.Count && IsSymbolChar(sql, tokens[i], ','))
            {
                i++;
                continue;
            }

            return false;   // the statement's own command starts here: none of its CTEs locks rows
        }

        return false;
    }

    /// <summary>The token index of the parenthesis that closes the one at <paramref name="openIndex"/>, or -1.</summary>
    private static int MatchingParenthesis(string sql, List<PgToken> tokens, int openIndex)
    {
        var depth = 0;
        for (var j = openIndex; j < tokens.Count; j++)
        {
            if (IsSymbolChar(sql, tokens[j], '('))
            {
                depth++;
            }
            else if (IsSymbolChar(sql, tokens[j], ')'))
            {
                depth--;
                if (depth == 0)
                {
                    return j;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// The one column a CTE body yields: its column list's single name, or the name of its single select item — the
    /// last word of <c>id</c>, <c>j.id</c> or <c>id AS key</c>. <see langword="null"/> when the body yields several
    /// columns or none can be named.
    /// </summary>
    private static string? SingleColumnName(string body, List<string>? cteColumns)
    {
        if (cteColumns is { Count: 1 })
        {
            return cteColumns[0];
        }

        if (cteColumns is { Count: > 1 })
        {
            return null;
        }

        var tokens = PgWireSql.Significant(body);
        if (tokens.Count == 0 || !tokens[0].Is(body, "SELECT"))
        {
            return null;
        }

        List<PgToken> item = [];
        var depth = 0;
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == PgTokenKind.Symbol)
            {
                if (body[token.Start] == '(')
                {
                    depth++;
                }
                else if (body[token.Start] == ')')
                {
                    depth--;
                }
                else if (depth == 0 && body[token.Start] == ',')
                {
                    return null;   // more than one select item
                }
            }

            if (depth == 0 && token.Is(body, "FROM"))
            {
                break;
            }

            item.Add(token);
        }

        if (item.Count == 0)
        {
            return null;
        }

        var last = item[^1];
        return last.Kind is PgTokenKind.Word or PgTokenKind.QuotedName ? last.Text(body) : null;
    }

    /// <summary>Whether a token is the single-character symbol <paramref name="symbol"/>.</summary>
    private static bool IsSymbolChar(string sql, PgToken token, char symbol) =>
        token.Kind == PgTokenKind.Symbol && token.Length > 0 && sql[token.Start] == symbol;

    /// <summary>The SQL literal of a value the lifted subquery named, or <see langword="null"/> when it is not one.</summary>
    private static string? LiteralOf(object? value) => value switch
    {
        null or DBNull => "NULL",
        int or long or short or byte or sbyte or ushort or uint => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        _ => null,
    };

    /// <summary>The locking mode a rewritten statement asked for: NOWAIT, SKIP LOCKED, or the plain (waiting) form.</summary>
    private static RowLockMode RowLockModeOf(PgWireSql.PgRewriteOutcome rewrite)
    {
        if (rewrite.LockingClauses.Any(static clause => clause.Contains("NOWAIT", StringComparison.OrdinalIgnoreCase)))
        {
            return RowLockMode.NoWait;
        }

        return rewrite.LockingClauses.Any(static clause => clause.Contains("SKIP LOCKED", StringComparison.OrdinalIgnoreCase))
            ? RowLockMode.SkipLocked
            : RowLockMode.Wait;
    }

    /// <summary>The row's key as the store knows it — its primary key value in invariant text — or null when absent.</summary>
    private static string? RowKeyOf(Dictionary<string, object> row, string keyColumn)
    {
        foreach (var (column, value) in row)
        {
            if (string.Equals(column, keyColumn, StringComparison.OrdinalIgnoreCase))
            {
                return value switch
                {
                    null or DBNull => null,
                    string text => text,
                    IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                    _ => value.ToString(),
                };
            }
        }

        return null;
    }

    /// <summary>How one statement of a simple query ended.</summary>
    private enum StatementOutcome
    {
        Completed,
        Failed,
        Disconnected,
    }

    /// <summary>
    /// Runs one statement of a simple query and writes its result: RowDescription and DataRows for rows, then
    /// CommandComplete; or an ErrorResponse. It writes no ReadyForQuery, which ends the whole query.
    /// </summary>
    private async Task<StatementOutcome> ExecuteSimpleStatementAsync(
        string statement,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        using var dialectScope = session.PushDialect();
        var command = PgWireTransaction.Classify(statement);
        if (command != PgTransactionCommand.None)
        {
            return await RunTransactionCommandAsync(command, statement, transaction, writer, cancellationToken)
                ? StatementOutcome.Completed
                : StatementOutcome.Failed;
        }

        if (transaction.Failed)
        {
            await writer.WriteErrorResponseAsync("25P02", AbortedTransactionMessage, cancellationToken);
            return StatementOutcome.Failed;
        }

        // SET, SHOW, RESET, DISCARD and EXPLAIN are answered here, and a write is refused in a read-only transaction.
        if (await TryRunSessionStatementAsync(statement, session, transaction, writer, [], withDescription: true, parameters: null, cancellationToken) is { } ran)
        {
            return ran ? StatementOutcome.Completed : StatementOutcome.Failed;
        }

        if (await RefuseCatalogQueryReadingProtectedTableAsync(statement, session, writer, cancellationToken))
        {
            return StatementOutcome.Failed;
        }

        // Intercept pg_catalog / information_schema queries before reaching the engine
        if (_pgCatalogService.TryHandleCatalogQuery(
                statement,
                session.DatabaseInstance.Database,
                session.DatabaseInstance.Configuration.Name,
                session.UserName ?? AnonymousUser,
                null,
                out var catalog))
        {
            await WriteCatalogResultAsync(catalog.Rows, catalog.Columns, catalog.ColumnTypes, [], writer, withDescription: true, cancellationToken);
            return StatementOutcome.Completed;
        }

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);

        // The engine's names for what a PostgreSQL client writes: "public"."t" is t, and a locking clause is dropped,
        // the statement then run as a write in a transaction, which locks the database for it.
        var clientStatement = statement;   // the statement as the client wrote it, for the unlock of a SKIP LOCKED subquery (issue #917)
        statement = PgWireSql.RewriteWithOutcome(statement, out var rewrite);
        var locksRows = rewrite.LocksRows;

        try
        {
            var returning = PgWireSql.ReturnsRows(statement);
            if (IsRowReturningStatement(statement) || returning)
            {
                if (returning && !await AllowWriteAsync(session, transaction, statement, writer, cancellationToken))
                {
                    return StatementOutcome.Failed;
                }

                // Execute query, under the database's transaction gate; a write that returns rows is still a write.
                // On a multi-writer database a locking clause is a read that claims rows afterwards (R6), not a write.
                var write = returning || (locksRows && session.HasActiveTransaction && !session.DatabaseInstance.IsMultiWriter);

                // SKIP LOCKED claims the rows as the statement scans them, so the LIMIT must not cut the result before
                // the locks are applied (issue #917, the reporter's finding 2).
                var detachLimit = SkipLockedLimitToApplyLater(session, rewrite, statement, null, out var unlimitedSql, out var limit, out var offset);
                var result = await transaction.RunAsync(
                    connection, write, () => connection.Database.ExecuteQuery(
                        LiftSkipLockedSubquery(session, transaction, connection.Database, clientStatement, detachLimit ? unlimitedSql : statement, null, cancellationToken).Sql,
                        []), cancellationToken);

                // Row-level policy: filter results by tenant discriminator
                if (_rowLevelPolicyEngine is not null && result.Count > 0)
                {
                    var queryTable = ExtractSelectTable(statement);
                    if (queryTable is not null)
                    {
                        result = _rowLevelPolicyEngine.FilterRows(
                            session.DatabaseInstance.Configuration.Name,
                            queryTable,
                            PolicyTenant(session, transaction),
                            result);
                    }
                }

                // Requirement R-CW (R6): the rows the statement locked are claimed for the session — SKIP LOCKED drops
                // the ones another session holds, NOWAIT answers 55P03, FOR UPDATE waits for the holder.
                result = await ApplyRowLocksAsync(
                    session, statement, rewrite, result, cancellationToken, ClaimBudget(detachLimit, limit, offset));
                if (detachLimit)
                {
                    result = PgWireSql.Slice(result, limit, offset);
                }

                // A dropped row-locking clause is said out loud before the rows (issue #912): one notice per statement.
                await WriteLockingNoticeAsync(session, rewrite, transaction, writer, cancellationToken);

                // Send row description, an empty result's too; a simple query's results are always text
                var fields = ResultFields(statement, connection.Database, result, []);
                if (fields.Length > 0)
                {
                    await writer.WriteRowDescriptionAsync(fields, cancellationToken);

                    // Send data rows
                    foreach (var row in result)
                    {
                        await writer.WriteDataRowAsync(RowCells(row, fields), cancellationToken);
                    }
                }

                // Send command completion
                await writer.WriteCommandCompleteAsync(BuildCommandTag(statement, result.Count), cancellationToken);
            }
            else
            {
                // Row-level policy: validate writes against tenant discriminator
                if (_rowLevelPolicyEngine is not null)
                {
                    var writeDecision = _rowLevelPolicyEngine.ValidateWriteStatement(
                        session.DatabaseInstance.Configuration.Name,
                        statement,
                        PolicyTenant(session, transaction));

                    if (!writeDecision.IsAllowed)
                    {
                        await writer.WriteErrorResponseAsync("42501", writeDecision.DenialReason ?? "Row-level policy denied the write.", cancellationToken);
                        return StatementOutcome.Failed;
                    }
                }

                // The rows the statement changed, as the gRPC write path and the ADO.NET provider report them.
                var capture = ChangeCapture.Prepare(session, connection.Database, statement, null);
                var changed = await transaction.RunAsync(connection, write: true, () =>
                {
                    connection.Database.ExecuteSQL(statement);
                    return connection.Database.GetLastChanges();
                }, cancellationToken);
                ChangeCapture.Record(session, capture, connection.Database, (int)changed);
                await WriteLockingNoticeAsync(session, rewrite, transaction, writer, cancellationToken);
                await writer.WriteCommandCompleteAsync(BuildCommandTag(statement, changed), cancellationToken);
            }
        }
        catch (Exception ex) when (IsClientDisconnect(ex))
        {
            // The peer vanished while the server was producing the response. Writing an error response
            // now would only fail again, so report the disconnect and end the message handling here.
            _logger.LogInformation("Binary protocol client disconnected while executing a query");
            return StatementOutcome.Disconnected;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Query execution failed: {Query}", statement);
            await writer.WriteErrorResponseAsync(ErrorCode(ex), ex.Message, cancellationToken);
            return StatementOutcome.Failed;
        }

        return StatementOutcome.Completed;
    }

    /// <summary>
    /// Handles a parse message (prepared statement).
    /// Stores the statement text keyed by statement name for later Bind/Execute.
    /// </summary>
    private async Task HandleParseAsync(
        ProtocolMessage message, ClientSession session, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        var reader = new MemoryStream(message.Payload);
        var statementName = await ReadNullTerminatedStringAsync(reader);
        var queryText = await ReadNullTerminatedStringAsync(reader);

        // The parameters' type OIDs, 0 where the client leaves one to the server: Bind decodes binary values by them.
        int typeCount = reader.Position < reader.Length ? ReadInt16(reader) : 0;
        var parameterTypes = new int[Math.Max(typeCount, 0)];
        for (var i = 0; i < parameterTypes.Length; i++)
        {
            parameterTypes[i] = ReadInt32(reader);
        }

        var preparedSql = TranslateDollarParameters(PgWireCasts.Rewrite(queryText), out var parameterCount);
        if (!await AuthorizeStatementAsync(session, preparedSql, "Parse", writer, cancellationToken))
        {
            return;
        }

        var processId = session.SessionId.GetHashCode();
        var statements = _preparedStatements.GetOrAdd(processId, _ => new Dictionary<string, PreparedPortal>());
        statements[statementName] = new PreparedPortal(preparedSql)
        {
            ParameterTypeOids = parameterTypes,
            ParameterCount = Math.Max(parameterCount, parameterTypes.Length),
        };

        await writer.WriteParseCompleteAsync(cancellationToken);
    }

    /// <summary>
    /// Handles a bind message.
    /// Reads parameter values from the payload and attaches them to the prepared statement.
    /// </summary>
    private async Task HandleBindAsync(
        ProtocolMessage message, ClientSession session, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        var reader = new MemoryStream(message.Payload);
        var portalName = await ReadNullTerminatedStringAsync(reader);
        var statementName = await ReadNullTerminatedStringAsync(reader);

        // Read parameter format codes (0 = text, 1 = binary): none for all text, one for all, or one each.
        var formatCodeCount = ReadInt16(reader);
        var parameterFormats = new short[Math.Max((int)formatCodeCount, 0)];
        for (var i = 0; i < parameterFormats.Length; i++)
        {
            parameterFormats[i] = ReadInt16(reader);
        }

        var processId = session.SessionId.GetHashCode();
        PreparedPortal? portal = null;
        if (_preparedStatements.TryGetValue(processId, out var statements))
        {
            _ = statements.TryGetValue(statementName, out portal);

            // A Bind replaces the portal of its name, as in PostgreSQL: no other statement keeps it, or an Execute of
            // the name could run that statement instead (an earlier INSERT, again, rather than the SELECT just bound).
            foreach (var other in statements.Values)
            {
                if (!ReferenceEquals(other, portal) && other.BoundPortalName == portalName)
                {
                    other.BoundPortalName = null;
                    other.Parameters = null;
                    other.DescribedRows = null;
                }
            }
        }

        // Read parameter values (positional, in '$1', '$2', ... / '?' order): text stays a string, binary is decoded by
        // the type Parse gave the parameter.
        var parameterTypes = portal?.ParameterTypeOids ?? [];
        var parameterCount = ReadInt16(reader);
        var parameters = new Dictionary<string, object?>(parameterCount);
        for (var i = 0; i < parameterCount; i++)
        {
            var valueLength = ReadInt32(reader);
            if (valueLength == -1)
            {
                parameters[i.ToString(CultureInfo.InvariantCulture)] = null;
                continue;
            }

            var buffer = new byte[valueLength];
            reader.ReadExactly(buffer);
            try
            {
                parameters[i.ToString(CultureInfo.InvariantCulture)] = PgParameterDecoder.Decode(
                    buffer, PgParameterDecoder.FormatOf(parameterFormats, i), i < parameterTypes.Length ? parameterTypes[i] : 0);
            }
            catch (PgParameterException ex)
            {
                // The portal was not created: an Execute of it must not run with an earlier binding's values.
                if (portal is not null)
                {
                    portal.BoundPortalName = portalName;
                    portal.Parameters = null;
                    portal.BindFailed = true;
                }

                await writer.WriteErrorResponseAsync(ex.SqlState, $"parameter ${i + 1}: {ex.Message}", cancellationToken);
                return;
            }
        }

        // Read result format codes: the portal's columns are described and sent in these.
        var resultFormatCodeCount = ReadInt16(reader);
        var resultFormats = new short[resultFormatCodeCount];
        for (var i = 0; i < resultFormatCodeCount; i++)
        {
            resultFormats[i] = ReadInt16(reader);
        }

        if (portal is not null)
        {
            portal.BindFailed = false;
            portal.BoundPortalName = portalName;
            portal.Parameters = parameters.Count > 0 ? parameters : null;
            portal.ResultFormats = resultFormats;
            portal.DescribedRows = null; // read with the previous binding's parameters
        }

        await writer.WriteBindCompleteAsync(cancellationToken);
    }

    /// <summary>
    /// Handles an execute message.
    /// Runs the query that was previously parsed and bound.
    /// </summary>
    private async Task HandleExecuteAsync(
        ProtocolMessage message,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        using var dialectScope = session.PushDialect();
        var reader = new MemoryStream(message.Payload);
        var portalName = await ReadNullTerminatedStringAsync(reader);

        var processId = session.SessionId.GetHashCode();
        PreparedPortal? portal = null;

        if (_preparedStatements.TryGetValue(processId, out var statements))
        {
            portal = FindPortal(statements, portalName);
        }

        if (portal is null)
        {
            await writer.WriteErrorResponseAsync("26000", "prepared statement does not exist", cancellationToken);
            return;
        }

        if (portal.BindFailed)
        {
            await writer.WriteErrorResponseAsync("34000", $"portal \"{portalName}\" does not exist", cancellationToken);
            return;
        }

        if (!await AuthorizeStatementAsync(session, portal.Sql, "Execute", writer, cancellationToken))
        {
            return;
        }

        // The rows Describe read for this portal, used once; this Execute may change what any other portal's would be.
        var describedRows = portal.DescribedRows;
        ForgetDescribedRows(statements!);

        // The Executes up to Sync run in one implicit transaction, unless one is open; BEGIN, COMMIT and ROLLBACK
        // control it.
        var command = PgWireTransaction.Classify(portal.Sql);
        if (command != PgTransactionCommand.None)
        {
            _ = await RunTransactionCommandAsync(command, portal.Sql, transaction, writer, cancellationToken);
            return;
        }

        if (transaction.Failed)
        {
            await writer.WriteErrorResponseAsync("25P02", AbortedTransactionMessage, cancellationToken);
            return;
        }

        if (!PgWireSql.IsExclusiveSchemaStatement(portal.Sql))
        {
            transaction.BeginImplicit();
        }

        // Enforce per-tenant request rate/batch and storage quota
        if (_tenantQuotaEnforcementService is not null)
        {
            try
            {
                await _tenantQuotaEnforcementService
                    .EnsureRequestQuotaAsync(session.TenantId, "binary/execute", cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                await _tenantQuotaEnforcementService
                    .EnsureStorageQuotaAsync(
                        session.TenantId,
                        session.DatabaseInstance.Configuration.DatabasePath,
                        "binary/execute",
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TenantQuotaExceededException ex)
            {
                await writer.WriteErrorResponseAsync("53400", ex.Message, cancellationToken);
                return;
            }
        }

        if (await TryRunSessionStatementAsync(portal.Sql, session, transaction, writer, portal.ResultFormats, withDescription: false, portal.Parameters, cancellationToken) is not null)
        {
            return;
        }

        if (await RefuseCatalogQueryReadingProtectedTableAsync(portal.Sql, session, writer, cancellationToken))
        {
            return;
        }

        // Intercept pg_catalog / information_schema queries via extended query protocol
        if (_pgCatalogService.TryHandleCatalogQuery(
                portal.Sql,
                session.DatabaseInstance.Database,
                session.DatabaseInstance.Configuration.Name,
                session.UserName ?? AnonymousUser,
                portal.Parameters,
                out var catalog))
        {
            // Execute sends rows only: in the extended protocol the columns are described at Describe, and a statement's
            // rows go in the types its Describe reported.
            var types = portal.StatementTypeOids is { } described && described.Length == catalog.Columns.Count ? described : [.. catalog.ColumnTypes];
            await WriteCatalogResultAsync(catalog.Rows, catalog.Columns, types, portal.ResultFormats, writer, withDescription: false, cancellationToken);
            return;
        }

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);

        try
        {
            var clientSql = portal.Sql.Trim();
            var sql = PgWireSql.RewriteWithOutcome(clientSql, out var rewrite);
            var locksRows = rewrite.LocksRows;
            var parameters = portal.Parameters ?? new Dictionary<string, object?>();
            var returning = PgWireSql.ReturnsRows(sql);
            if (IsRowReturningStatement(sql) || returning)
            {
                if (returning && !await AllowWriteAsync(session, transaction, sql, writer, cancellationToken))
                {
                    return;
                }

                // A SELECT Describe already ran is not run again; a write that returns rows is still a write.
                // On a multi-writer database a locking clause is a read that claims rows afterwards (R6), not a write.
                var write = returning || (locksRows && session.HasActiveTransaction && !session.DatabaseInstance.IsMultiWriter);

                // SKIP LOCKED claims the rows as the statement scans them, so the LIMIT must not cut the result before
                // the locks are applied (issue #917, the reporter's finding 2). Rows Describe already read were cut the
                // same way there; here the query is the one that runs.
                var unlimitedSql = sql;
                var limit = -1;
                var offset = 0;
                var detachLimit = describedRows is null
                    && SkipLockedLimitToApplyLater(session, rewrite, sql, parameters, out unlimitedSql, out limit, out offset);
                var result = describedRows;
                if (result is null)
                {
                    // The lift runs inside the transaction (as the whole statement does): its own locking SELECT has to
                    // see the session's uncommitted writes, and claim in the session's transaction.
                    result = await transaction.RunAsync(connection, write, () =>
                    {
                        var lifted = LiftSkipLockedSubquery(session, transaction, connection.Database, clientSql, detachLimit ? unlimitedSql : sql, parameters, cancellationToken);
                        return QueryPortal(session, transaction, connection.Database, lifted.Sql, lifted.Parameters ?? parameters);
                    }, cancellationToken);
                }

                // Requirement R-CW (R6): the rows the statement locked are claimed for the session.
                result = await ApplyRowLocksAsync(
                    session, sql, rewrite, result, cancellationToken, ClaimBudget(detachLimit, limit, offset));
                if (detachLimit)
                {
                    result = PgWireSql.Slice(result, limit, offset);
                }

                // A dropped row-locking clause is said out loud before the rows (issue #912): one notice per statement.
                await WriteLockingNoticeAsync(session, rewrite, transaction, writer, cancellationToken);

                if (result.Count > 0)
                {
                    // The same types and formats Describe reported for the portal.
                    var fields = WithStatementTypes(ResultFields(sql, connection.Database, result, portal.ResultFormats), portal);
                    foreach (var row in result)
                    {
                        await writer.WriteDataRowAsync(RowCells(row, fields), cancellationToken);
                    }
                }

                await writer.WriteCommandCompleteAsync(BuildCommandTag(sql, result.Count), cancellationToken);
            }
            else
            {
                // Row-level policy: validate writes against tenant discriminator
                if (_rowLevelPolicyEngine is not null)
                {
                    var writeDecision = _rowLevelPolicyEngine.ValidateWriteStatement(
                        session.DatabaseInstance.Configuration.Name,
                        sql,
                        PolicyTenant(session, transaction));

                    if (!writeDecision.IsAllowed)
                    {
                        await writer.WriteErrorResponseAsync("42501", writeDecision.DenialReason ?? "Row-level policy denied the write.", cancellationToken);
                        return;
                    }
                }

                // The rows the statement changed, as the gRPC write path and the ADO.NET provider report them.
                var capture = ChangeCapture.Prepare(session, connection.Database, sql, parameters);
                var changed = await transaction.RunAsync(connection, write: true, () =>
                {
                    connection.Database.ExecuteSQL(sql, parameters);
                    return connection.Database.GetLastChanges();
                }, cancellationToken);
                ChangeCapture.Record(session, capture, connection.Database, (int)changed);
                await WriteLockingNoticeAsync(session, rewrite, transaction, writer, cancellationToken);
                await writer.WriteCommandCompleteAsync(BuildCommandTag(sql, changed), cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Execute failed for prepared statement");
            await writer.WriteErrorResponseAsync(ErrorCode(ex), ex.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Handles a close message. Removes the named statement or portal.
    /// </summary>
    private async Task HandleCloseAsync(
        ProtocolMessage message, ClientSession session, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        var processId = session.SessionId.GetHashCode();
        if (message.Payload.Length > 0)
        {
            var reader = new MemoryStream(message.Payload, 1, message.Payload.Length - 1);
            var name = await ReadNullTerminatedStringAsync(reader);

            if (_preparedStatements.TryGetValue(processId, out var statements))
            {
                statements.Remove(name);
            }
        }

        await writer.WriteCloseCompleteAsync(cancellationToken);
    }

    /// <summary>
    /// Handles a describe message. A statement (<c>'S'</c>) is answered with ParameterDescription and then
    /// RowDescription or NoData; a portal (<c>'P'</c>), whose parameters are already bound, with RowDescription or
    /// NoData alone. Npgsql describes a portal for every command and stops at a message it did not ask for.
    /// </summary>
    private async Task HandleDescribeAsync(
        ProtocolMessage message,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        using var dialectScope = session.PushDialect();
        if (message.Payload.Length == 0)
        {
            await writer.WriteParameterDescriptionAsync([], cancellationToken);
            await writer.WriteNoDataAsync(cancellationToken);
            return;
        }

        var kind = (char)message.Payload[0];
        if (kind is not ('S' or 'P'))
        {
            await writer.WriteErrorResponseAsync(ProtocolViolationState, $"invalid DESCRIBE message subtype {(int)kind}", cancellationToken);
            return;
        }

        var reader = new MemoryStream(message.Payload, 1, message.Payload.Length - 1);
        var name = await ReadNullTerminatedStringAsync(reader);

        var processId = session.SessionId.GetHashCode();
        PreparedPortal? portal = null;
        if (_preparedStatements.TryGetValue(processId, out var statements))
        {
            portal = kind == 'S' ? statements.GetValueOrDefault(name) : FindPortal(statements, name);
        }

        if (portal is not null && !await AuthorizeStatementAsync(session, portal.Sql, "Describe", writer, cancellationToken))
        {
            return;
        }

        if (kind == 'S')
        {
            // Every parameter, in the type Parse gave it, or text where it left the type to the server: a client binds
            // as many values as this describes (Npgsql's Prepare reads it).
            await writer.WriteParameterDescriptionAsync(portal?.DescribedParameterTypes() ?? [], cancellationToken);
        }

        // A portal's columns go in the formats its Bind asked for; a statement's are not known yet, so text.
        IReadOnlyList<short> formats = kind == 'P' && portal is not null ? portal.ResultFormats : [];

        if (portal is not null && await RefuseCatalogQueryReadingProtectedTableAsync(portal.Sql, session, writer, cancellationToken))
        {
            return;
        }

        // A catalog query is answered by the catalog service, not the engine, at Execute too; describe its columns from
        // there, as Execute sends its rows without a RowDescription. A statement is not bound yet, so it runs with every
        // parameter NULL: its columns and their types come from its SQL, not its rows, and its Executes keep them.
        if (portal is not null && _pgCatalogService.TryHandleCatalogQuery(
                portal.Sql,
                session.DatabaseInstance.Database,
                session.DatabaseInstance.Configuration.Name,
                session.UserName ?? AnonymousUser,
                portal.Parameters ?? UnboundParameters(portal.ParameterCount),
                out var catalog))
        {
            if (kind == 'S')
            {
                portal.StatementTypeOids = [.. catalog.ColumnTypes];
            }

            if (catalog.Columns.Count > 0)
            {
                await writer.WriteRowDescriptionAsync(CatalogFields(catalog.Columns, catalog.ColumnTypes, formats), cancellationToken);
            }
            else
            {
                await writer.WriteNoDataAsync(cancellationToken);
            }

            return;
        }

        // SET, RESET and DISCARD answer no rows; SHOW and EXPLAIN one text column. Execute runs them.
        if (portal is not null && (transaction.Settings.Describe(portal.Sql) ?? (PgExplain.IsExplain(portal.Sql) ? [PgExplain.Column] : null)) is { } sessionColumns)
        {
            if (sessionColumns.Count > 0)
            {
                await writer.WriteRowDescriptionAsync(CatalogFields([.. sessionColumns], formats), cancellationToken);
            }
            else
            {
                await writer.WriteNoDataAsync(cancellationToken);
            }

            return;
        }

        // An advisory-lock call (issue #914) answers one column — bool for the try and unlock forms, text (the empty
        // void) for the blocking ones: described from the statement, without taking any lock here.
        if (portal is not null && PgAdvisoryLocks.TryParse(portal.Sql, out var advisoryCall))
        {
            var advisoryType = advisoryCall.ReturnsBoolean ? PgAdvisoryLocks.BoolOid : PgAdvisoryLocks.TextOid;
            if (kind == 'S')
            {
                portal.StatementTypeOids = [advisoryType];
            }

            await writer.WriteRowDescriptionAsync(CatalogFields([advisoryCall.ColumnName], [advisoryType], formats), cancellationToken);
            return;
        }

        // An advisory-lock statement whose arguments are not supported: the function exists, so say that rather than
        // letting the engine answer "no such function" (issue #914 follow-up).
        if (portal is not null && PgAdvisoryLocks.UnsupportedCallMessage(portal.Sql) is { } unsupportedAdvisory)
        {
            await writer.WriteErrorResponseAsync("42883", unsupportedAdvisory, cancellationToken);
            return;
        }

        // The pg_notify function form (issue #915) answers one text column — the empty void — described from the
        // statement without notifying here.
        if (portal is not null && PgNotifySql.TryParse(portal.Sql, out var notifyCall) && notifyCall.ReturnsRows)
        {
            if (kind == 'S')
            {
                portal.StatementTypeOids = [PgNotifySql.TextOid];
            }

            await writer.WriteRowDescriptionAsync(CatalogFields(["pg_notify"], [PgNotifySql.TextOid], formats), cancellationToken);
            return;
        }

        PgWireSql.PgRewriteOutcome describedRewrite = default;
        var describedSql = portal is null ? string.Empty : PgWireSql.RewriteWithOutcome(portal.Sql.Trim(), out describedRewrite);
        var describedLocks = describedRewrite.LocksRows;

        // A write's RETURNING columns are described from its table, not by running it: Execute runs it, in its transaction.
        if (portal is not null && PgWireSql.ReturnsRows(describedSql))
        {
            try
            {
                await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);
                var fields = ReturningFields(describedSql, connection.Database, formats);
                portal.StatementTypeOids = [.. fields.Select(static f => f.DataTypeId)];
                if (fields.Length > 0)
                {
                    await writer.WriteRowDescriptionAsync(fields, cancellationToken);
                    return;
                }
            }
            catch (Exception ex) when (!IsClientDisconnect(ex))
            {
                _logger.LogDebug(ex, "Describing the RETURNING columns failed: {Sql}", describedSql);
            }

            await writer.WriteNoDataAsync(cancellationToken);
            return;
        }

        if (portal is not null && IsDescribedByRunning(describedSql))
        {
            // A portal's columns come from running its SELECT, and it keeps the rows for its Execute, so it runs once. A
            // statement is not bound yet: run, it read every $n as NULL (a LIMIT $1 failed and answered NoData), so its
            // columns come from its projection and the schema instead, and their types are kept for its Executes.
            try
            {
                await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);
                List<Dictionary<string, object>> result = [];
                if (kind == 'P')
                {
                    // A portal is described by running its SELECT once and keeps the rows for its Execute (#683). The run
                    // goes through the connection's transaction, so it waits for (or sees) an open transaction like every
                    // other statement does (#706); a statement is not bound yet and is described from the schema (#704).
                    // A SKIP LOCKED statement is scanned, locked and only then limited here, because that is where its
                    // rows are decided (issue #917, the reporter's finding 2); Execute re-claims the same rows.
                    var detachLimit = SkipLockedLimitToApplyLater(session, describedRewrite, describedSql, portal.Parameters, out var unlimitedSql, out var limit, out var offset);
                    result = transaction.Failed
                        ? []
                        : await transaction.RunAsync(
                            connection,
                            write: describedLocks && session.HasActiveTransaction, // a locking SELECT locks here, where it runs
                            () => QueryPortal(session, transaction, connection.Database, detachLimit ? unlimitedSql : describedSql, portal.Parameters ?? new Dictionary<string, object?>()),
                            cancellationToken);
                    if (detachLimit)
                    {
                        result = await ApplyRowLocksAsync(
                            session, describedSql, describedRewrite, result, cancellationToken, ClaimBudget(detachLimit, limit, offset));
                        result = PgWireSql.Slice(result, limit, offset);
                    }

                    portal.DescribedRows = result;
                }

                // A SELECT matching no rows is still a result with columns, not NoData.
                var fields = WithStatementTypes(ResultFields(describedSql, connection.Database, result, formats), portal);
                if (kind == 'S')
                {
                    portal.StatementTypeOids = [.. fields.Select(static f => f.DataTypeId)];
                }
                if (fields.Length > 0)
                {
                    await writer.WriteRowDescriptionAsync(fields, cancellationToken);
                    return;
                }
            }
            catch
            {
                // Fall through to NoData
            }
        }

        await writer.WriteNoDataAsync(cancellationToken);
    }

    /// <summary>
    /// Handles a cancel request.
    /// Signals cancellation for the matching session's active query.
    /// </summary>
    private async Task HandleCancelRequestAsync(MemoryStream reader)
    {
        var buffer = new byte[8];
        await reader.ReadExactlyAsync(buffer);
        var processId = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(0, 4));

        if (_activeCancellations.TryGetValue(processId, out var cts))
        {
            _logger.LogInformation("Cancelling active query for process {ProcessId}", processId);
            await cts.CancelAsync();
        }
        else
        {
            _logger.LogDebug("Cancel request for process {ProcessId} — no active query found", processId);
        }
    }

    /// <summary>
    /// Writes a synthetic catalog result set to the client: RowDescription when asked (a simple query's answer),
    /// then the DataRows and CommandComplete. An extended-protocol Execute passes <paramref name="withDescription"/>
    /// <see langword="false"/>, as its columns were described at Describe.
    /// </summary>
    private static async Task WriteCatalogResultAsync(
        List<Dictionary<string, object?>> rows,
        List<string> columns,
        IReadOnlyList<int> types,
        IReadOnlyList<short> formats,
        BinaryProtocolWriter writer,
        bool withDescription,
        CancellationToken cancellationToken)
    {
        if (columns.Count == 0)
        {
            await writer.WriteCommandCompleteAsync("SELECT 0", cancellationToken);
            return;
        }

        var fields = CatalogFields(columns, types, formats);
        if (withDescription)
        {
            await writer.WriteRowDescriptionAsync(fields, cancellationToken);
        }

        foreach (var row in rows)
        {
            await writer.WriteDataRowAsync(CatalogCells(row, fields), cancellationToken);
        }

        await writer.WriteCommandCompleteAsync($"SELECT {rows.Count}", cancellationToken);
    }

    /// <summary>
    /// Runs a portal's SELECT and keeps only the rows the session's tenant may see: one path for Describe, which keeps
    /// the rows for Execute, and Execute, so both see the same rows.
    /// </summary>
    private List<Dictionary<string, object>> QueryPortal(
        ClientSession session, PgWireTransaction transaction, SharpCoreDB.Interfaces.IDatabase database, string sql, Dictionary<string, object?> parameters)
    {
        var result = database.ExecuteQuery(sql, parameters);

        // Row-level policy: filter results by tenant discriminator
        if (_rowLevelPolicyEngine is not null && result.Count > 0)
        {
            var queryTable = ExtractSelectTable(sql);
            if (queryTable is not null)
            {
                result = _rowLevelPolicyEngine.FilterRows(
                    session.DatabaseInstance.Configuration.Name,
                    queryTable,
                    PolicyTenant(session, transaction),
                    result);
            }
        }

        return result;
    }

    /// <summary>Lets go of every portal's described rows: a statement the session runs may change what they would be.</summary>
    private static void ForgetDescribedRows(Dictionary<string, PreparedPortal> statements)
    {
        foreach (var portal in statements.Values)
        {
            portal.DescribedRows = null;
        }
    }

    /// <summary>
    /// The portal Bind named, or else the one statement bound with no portal name: the same lookup for Describe and
    /// Execute, so a portal is described as it then runs.
    /// </summary>
    private static PreparedPortal? FindPortal(Dictionary<string, PreparedPortal> statements, string portalName)
        => statements.Values.FirstOrDefault(p => p.BoundPortalName == portalName)
           ?? statements.Values.FirstOrDefault(p => p.BoundPortalName is null or "");

    /// <summary>Every parameter of a statement not bound yet, as NULL, keyed as Bind keys them (<c>"0"</c>, <c>"1"</c> …).</summary>
    private static Dictionary<string, object?>? UnboundParameters(int count)
        => count == 0 ? null : Enumerable.Range(0, count).ToDictionary(static i => i.ToString(CultureInfo.InvariantCulture), static _ => (object?)null);

    /// <summary>The fields of an answer of text columns (SHOW, EXPLAIN), in the formats Bind asked for.</summary>
    private static FieldDescription[] CatalogFields(List<string> columns, IReadOnlyList<short> formats)
        => CatalogFields(columns, [], formats);

    /// <summary>
    /// The fields of a catalog answer, each column in the PostgreSQL type the catalog gave it (text where it gave
    /// none), in the formats Bind asked for. Describe and Execute run the same query, so they describe alike.
    /// </summary>
    private static FieldDescription[] CatalogFields(List<string> columns, IReadOnlyList<int> types, IReadOnlyList<short> formats)
        => [.. columns.Select((col, idx) => Field(col, idx, idx < types.Count ? types[idx] : 25, formats))];

    /// <summary>A catalog row's DataRow cells, each value converted to its column's type first (an OID kept as text sent as an oid).</summary>
    private static byte[]?[] CatalogCells(IReadOnlyDictionary<string, object?> row, FieldDescription[] fields)
        => [.. fields.Select(f => PgCatalogTypes.Encode(
            row.TryGetValue(f.Name, out var value) ? value : null,
            f.DataTypeId,
            (short)f.FormatCode))];

    /// <summary>
    /// The fields of a SELECT's result, an empty one included, each column typed by the schema when it is a plain
    /// column of the table (the same type map the catalog reports: DECIMAL is numeric, DATETIME timestamp, GUID uuid,
    /// BLOB bytea) and, for an expression, by its first value that is not NULL (text when every value is). A result
    /// with no rows carries no column names, so they are resolved from the statement's projection and the live schema
    /// (<see cref="QueryResultColumns"/>, as the gRPC and REST surfaces do). Describe and Execute derive them alike, so
    /// rows are sent as they were described. No fields when none can be resolved.
    /// </summary>
    private static FieldDescription[] ResultFields(
        string sql,
        SharpCoreDB.Interfaces.IDatabase database,
        List<Dictionary<string, object>> result,
        IReadOnlyList<short> formats)
    {
        var schemaTypes = SqlProjection.ResolveSchemaTypes(sql, database);
        if (result.Count > 0)
        {
            return [.. result[0].Keys.Select((column, idx) =>
                Field(column, idx, schemaTypes.TryGetValue(column, out var type) ? PgCatalogModel.TypeOid(type) : ColumnTypeOid(result, column), formats))];
        }

        return [.. QueryResultColumns.Resolve(sql, database, result).Select((column, idx) =>
            Field(column.Name, idx, schemaTypes.TryGetValue(column.Name, out var type) ? PgCatalogModel.TypeOid(type) : GetPostgreSqlTypeId(Type.GetType("System." + column.ClrType) ?? typeof(string)), formats))];
    }

    private static int ColumnTypeOid(List<Dictionary<string, object>> result, string column)
    {
        foreach (var row in result)
        {
            if (row.TryGetValue(column, out var value) && value is not null and not DBNull)
            {
                return GetPostgreSqlTypeId(value.GetType());
            }
        }

        return 25; // text
    }

    /// <summary>
    /// The fields with the column types the statement's Describe reported, when it was described and has the same
    /// number of columns: the client decodes every Execute of the statement with those types, so the values are sent
    /// in them (a COUNT typed text there is sent as text, not as int8).
    /// </summary>
    private static FieldDescription[] WithStatementTypes(FieldDescription[] fields, PreparedPortal portal)
    {
        if (portal.StatementTypeOids is not { } types || types.Length != fields.Length)
        {
            return fields;
        }

        return [.. fields.Select((field, i) => new FieldDescription
        {
            Name = field.Name,
            TableId = field.TableId,
            ColumnId = field.ColumnId,
            DataTypeId = types[i],
            DataTypeSize = field.DataTypeSize,
            TypeModifier = field.TypeModifier,
            FormatCode = field.FormatCode,
        })];
    }

    private static FieldDescription Field(string name, int index, int typeOid, IReadOnlyList<short> formats)
        => new()
        {
            Name = name,
            TableId = 0,
            ColumnId = (short)index,
            DataTypeId = typeOid,
            DataTypeSize = -1,
            TypeModifier = -1,
            FormatCode = PgValueEncoder.FormatOf(formats, index),
        };

    /// <summary>
    /// A row's DataRow cells, each its column's value in the column's type and format; <see langword="null"/> for
    /// SQL NULL, which the writer sends as length -1 so a client can tell it from an empty string.
    /// </summary>
    private static byte[]?[] RowCells<TValue>(IReadOnlyDictionary<string, TValue> row, FieldDescription[] fields)
        => [.. fields.Select(f => PgValueEncoder.Encode(
            row.TryGetValue(f.Name, out var value) ? value : null,
            f.DataTypeId,
            (short)f.FormatCode))];

    /// <summary>
    /// Runs the statements the endpoint answers itself, before the catalog, the gate and the engine: the advisory-lock
    /// functions (<see cref="PgAdvisoryLocks"/>, issue #914), SET, SHOW, RESET and DISCARD
    /// (<see cref="PgWireSessionSettings"/>) and EXPLAIN (<see cref="PgExplain"/>); and refuses, in a read-only
    /// transaction, a statement that writes, with PostgreSQL's SQLSTATE 25006.
    /// </summary>
    /// <returns><see langword="null"/> when the engine is to run the statement; otherwise whether it completed, its
    /// result or error already written.</returns>
    private async Task<bool?> TryRunSessionStatementAsync(
        string sql,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        IReadOnlyList<short> formats,
        bool withDescription,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken)
    {
        var settings = transaction.Settings;
        if (await TryRunAdvisoryLockAsync(sql, session, writer, formats, withDescription, parameters, cancellationToken) is { } advisory)
        {
            return advisory;
        }

        if (await TryRunNotifyAsync(sql, session, transaction, writer, formats, withDescription, cancellationToken) is { } notified)
        {
            return notified;
        }

        if (await TryRunPolicyStatementAsync(sql, session, writer, cancellationToken) is { } policy)
        {
            return policy;
        }

        if (settings.TryRun(sql, transaction.InTransaction, transaction.InTransaction && !transaction.Implicit, out var outcome))
        {
            if (outcome.ErrorCode is not null)
            {
                await writer.WriteErrorResponseAsync(outcome.ErrorCode, outcome.ErrorMessage!, cancellationToken);
                return false;
            }

            if (outcome.DiscardsAll && _preparedStatements.TryGetValue(session.SessionId.GetHashCode(), out var prepared))
            {
                prepared.Clear();
            }

            if (outcome.ColumnNames.Count > 0)
            {
                await WriteTextRowsAsync(writer, outcome.ColumnNames, outcome.Rows, formats, withDescription, cancellationToken);
            }

            await writer.WriteCommandCompleteAsync(outcome.Tag, cancellationToken);
            foreach (var (name, value) in outcome.Reported)
            {
                await writer.WriteParameterStatusAsync(name, value, cancellationToken);
            }

            return true;
        }

        if (settings.ReadOnly && PgWireSql.WriteCommand(sql) is { } command)
        {
            await writer.WriteErrorResponseAsync("25006", $"cannot execute {command} in a read-only transaction", cancellationToken);
            return false;
        }

        if (!PgExplain.IsExplain(sql))
        {
            return null;
        }

        try
        {
            await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);
            var lines = await transaction.RunAsync(
                connection,
                write: false,
                () => PgExplain.Explain(sql, explained => connection.Database.ExecuteQuery("EXPLAIN " + explained, [])),
                cancellationToken);
            await WriteTextRowsAsync(writer, [PgExplain.Column], [.. lines.Select(static l => new string?[] { l })], formats, withDescription, cancellationToken);
            await writer.WriteCommandCompleteAsync("EXPLAIN", cancellationToken);
            return true;
        }
        catch (NotSupportedException ex)
        {
            await writer.WriteErrorResponseAsync("0A000", ex.Message, cancellationToken);
            return false;
        }
        catch (Exception ex) when (!IsClientDisconnect(ex))
        {
            await writer.WriteErrorResponseAsync(ErrorCode(ex), ex.Message, cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// Answers the PostgreSQL advisory-lock functions (issue #914): <c>pg_advisory_xact_lock</c>,
    /// <c>pg_try_advisory_xact_lock</c>, <c>pg_advisory_lock</c>, <c>pg_try_advisory_lock</c> and
    /// <c>pg_advisory_unlock</c>. Like SET and SHOW they are answered before the database's transaction gate: a lock
    /// that waits for another session's lock must not wait for a transaction behind the gate, and taking one takes
    /// nothing from the gate. The try forms answer at once, the blocking forms wait with the gate's timeout (SQLSTATE
    /// 55P03, as a statement waiting for the gate gets), and the unlock answers whether this session held a
    /// session-scoped lock on that key.
    /// </summary>
    /// <returns><see langword="null"/> when the statement is not an advisory-lock call; otherwise whether it
    /// completed, its result or error already written.</returns>
    private async Task<bool?> TryRunAdvisoryLockAsync(
        string sql,
        ClientSession session,
        BinaryProtocolWriter writer,
        IReadOnlyList<short> formats,
        bool withDescription,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken)
    {
        if (!PgAdvisoryLocks.TryParse(sql, out var call))
        {
            // The function exists and only the argument form is unsupported: say so instead of letting the engine
            // answer "no such function" (issue #914 follow-up).
            if (PgAdvisoryLocks.UnsupportedCallMessage(sql) is { } unsupported)
            {
                await writer.WriteErrorResponseAsync("42883", unsupported, cancellationToken);
                return false;
            }

            return null;
        }

        var registry = session.DatabaseInstance.AdvisoryLocks;
        bool result;
        if (call.Function == AdvisoryLockFunction.UnlockAll)
        {
            // pg_advisory_unlock_all(): every session-scoped hold of the session, exclusive or shared (issue #920).
            registry.UnlockAllSession(session.SessionId);
            result = true;
        }
        else
        {
            // The key: the statement's literals, the portal's bound parameters, or hashtext/hashtextextended over one
            // of them (issue #914 follow-up). A parameter that was not bound, or a value that is not an integer, is
            // refused before any lock is taken.
            if (!PgAdvisoryLocks.TryResolveKey(call, parameters, out var key, out var keyErrorCode, out var keyErrorMessage))
            {
                await writer.WriteErrorResponseAsync(keyErrorCode!, keyErrorMessage!, cancellationToken);
                return false;
            }

            try
            {
                result = call.Function switch
                {
                    AdvisoryLockFunction.TryXactLock => registry.TryAcquire(session.SessionId, key, sessionScoped: false),
                    AdvisoryLockFunction.XactLock => await AcquireAdvisoryLockAsync(registry, session, key, sessionScoped: false, shared: false, cancellationToken),
                    AdvisoryLockFunction.TrySessionLock => registry.TryAcquire(session.SessionId, key, sessionScoped: true),
                    AdvisoryLockFunction.SessionLock => await AcquireAdvisoryLockAsync(registry, session, key, sessionScoped: true, shared: false, cancellationToken),
                    AdvisoryLockFunction.TryXactLockShared => registry.TryAcquire(session.SessionId, key, sessionScoped: false, shared: true),
                    AdvisoryLockFunction.XactLockShared => await AcquireAdvisoryLockAsync(registry, session, key, sessionScoped: false, shared: true, cancellationToken),
                    AdvisoryLockFunction.TrySessionLockShared => registry.TryAcquire(session.SessionId, key, sessionScoped: true, shared: true),
                    AdvisoryLockFunction.SessionLockShared => await AcquireAdvisoryLockAsync(registry, session, key, sessionScoped: true, shared: true, cancellationToken),
                    AdvisoryLockFunction.SessionUnlockShared => registry.UnlockShared(session.SessionId, key),
                    _ => registry.Unlock(session.SessionId, key),
                };
            }
            catch (PgTransactionBusyException ex)
            {
                // Another session held the key past the gate's timeout: the SQLSTATE a statement waiting for the gate gets.
                await writer.WriteErrorResponseAsync("55P03", ex.Message, cancellationToken);
                return false;
            }
        }

        var typeOid = call.ReturnsBoolean ? PgAdvisoryLocks.BoolOid : PgAdvisoryLocks.TextOid;
        var fields = CatalogFields([call.ColumnName], [typeOid], formats);
        if (withDescription)
        {
            await writer.WriteRowDescriptionAsync(fields, cancellationToken);
        }

        // The blocking forms answer void: a text column with an empty value, which is how PostgreSQL prints void.
        object cell = call.ReturnsBoolean ? result : string.Empty;
        await writer.WriteDataRowAsync([PgValueEncoder.Encode(cell, typeOid, (short)fields[0].FormatCode)], cancellationToken);
        await writer.WriteCommandCompleteAsync("SELECT 1", cancellationToken);
        return true;
    }

    private static async Task<bool> AcquireAdvisoryLockAsync(
        AdvisoryLockRegistry registry,
        ClientSession session,
        AdvisoryLockKey key,
        bool sessionScoped,
        bool shared,
        CancellationToken cancellationToken)
    {
        await registry.AcquireAsync(session.SessionId, key, sessionScoped, shared, PgWireTransaction.GateTimeout, cancellationToken);
        return true;
    }

    /// <summary>
    /// Answers the row-level security statements of the wire endpoint (issue #916 — the bridge onto the
    /// discriminator-column policy model): <c>CREATE POLICY name ON table USING (column = current_tenant())</c> (or
    /// <c>current_setting('app.tenant')</c>), <c>DROP POLICY [IF EXISTS] name ON table</c> and
    /// <c>ALTER TABLE table ENABLE | DISABLE ROW LEVEL SECURITY</c>. A policy lives in the repository's catalog (the
    /// master database), so it survives a restart; there is one policy per table, and a predicate outside the
    /// supported shape is refused with SQLSTATE 0A000 naming what is supported rather than accepted silently.
    /// </summary>
    /// <returns><see langword="null"/> when the statement is not a row-level security statement; otherwise whether it
    /// completed, its result or error already written.</returns>
    private async Task<bool?> TryRunPolicyStatementAsync(
        string sql,
        ClientSession session,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        if (!PgPolicySql.TryParse(sql, out var call))
        {
            return null;
        }

        if (_rowLevelPolicyEngine is null || _rowLevelPolicyRepository is null)
        {
            await writer.WriteErrorResponseAsync(
                "0A000",
                "row-level security policies need the server's policy repository, which this deployment did not load",
                cancellationToken);
            return false;
        }

        if (!call.IsSupported)
        {
            await writer.WriteErrorResponseAsync("0A000", call.ErrorMessage ?? "unsupported row-level security statement", cancellationToken);
            return false;
        }

        var databaseName = session.DatabaseInstance.Configuration.Name;
        var policies = await _rowLevelPolicyRepository.GetPoliciesAsync(databaseName, cancellationToken);
        var existing = policies.FirstOrDefault(p => string.Equals(p.TableName, call.TableName, StringComparison.OrdinalIgnoreCase));

        switch (call.Command)
        {
            case PgPolicyCommand.CreatePolicy:
                if (existing is not null)
                {
                    await writer.WriteErrorResponseAsync(
                        "42710",
                        string.Equals(existing.PolicyName, call.PolicyName, StringComparison.OrdinalIgnoreCase)
                            ? $"policy \"{call.PolicyName}\" for table \"{call.TableName}\" already exists"
                            : $"table \"{call.TableName}\" already has a row-level policy; one policy per table is supported",
                        cancellationToken);
                    return false;
                }

                if (!await ValidatePolicyTargetAsync(session, call, writer, cancellationToken))
                {
                    return false;
                }

                _ = await _rowLevelPolicyRepository.CreatePolicyAsync(
                    "*", databaseName, call.TableName, call.DiscriminatorColumn, RowLevelPolicyMode.Enforced, call.PolicyName, cancellationToken);
                await writer.WriteCommandCompleteAsync("CREATE POLICY", cancellationToken);
                return true;

            case PgPolicyCommand.DropPolicy:
                if (existing is null || (existing.PolicyName is not null && !string.Equals(existing.PolicyName, call.PolicyName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (call.IfExists)
                    {
                        await writer.WriteCommandCompleteAsync("DROP POLICY", cancellationToken);
                        return true;
                    }

                    await writer.WriteErrorResponseAsync("42704", $"policy \"{call.PolicyName}\" for table \"{call.TableName}\" does not exist", cancellationToken);
                    return false;
                }

                await _rowLevelPolicyRepository.RemovePolicyAsync(databaseName, call.TableName, cancellationToken);
                await writer.WriteCommandCompleteAsync("DROP POLICY", cancellationToken);
                return true;

            default:
                var enable = call.Command == PgPolicyCommand.EnableRowSecurity;
                if (existing is null)
                {
                    if (!enable)
                    {
                        await writer.WriteCommandCompleteAsync("ALTER TABLE", cancellationToken); // nothing to disable, as PostgreSQL allows
                        return true;
                    }

                    await writer.WriteErrorResponseAsync(
                        "0A000",
                        $"row-level security for table \"{call.TableName}\" needs a policy: run CREATE POLICY first",
                        cancellationToken);
                    return false;
                }

                _ = await _rowLevelPolicyRepository.SetPolicyModeAsync(
                    databaseName, call.TableName, enable ? RowLevelPolicyMode.Enforced : RowLevelPolicyMode.Disabled, cancellationToken);
                await writer.WriteCommandCompleteAsync("ALTER TABLE", cancellationToken);
                return true;
        }
    }

    /// <summary>
    /// Answers the LISTEN/NOTIFY statements of the wire endpoint (issue #915): <c>LISTEN channel</c>,
    /// <c>UNLISTEN channel</c>, <c>UNLISTEN *</c>, <c>NOTIFY channel [, 'payload']</c> and
    /// <c>SELECT pg_notify('channel' [, 'payload'])</c>. Like SET and the advisory locks they are answered before the
    /// database's transaction gate: LISTEN takes no storage lock, and a NOTIFY is queued on the session's transaction
    /// and published when it commits — or at once when the statement stands outside one. A payload over PostgreSQL's
    /// 8000 bytes (or a channel name over 63) is refused with 22023 before anything is queued.
    /// </summary>
    /// <returns><see langword="null"/> when the statement is not a LISTEN/NOTIFY statement; otherwise whether it
    /// completed, its result or error already written.</returns>
    private async Task<bool?> TryRunNotifyAsync(
        string sql,
        ClientSession session,
        PgWireTransaction transaction,
        BinaryProtocolWriter writer,
        IReadOnlyList<short> formats,
        bool withDescription,
        CancellationToken cancellationToken)
    {
        if (!PgNotifySql.TryParse(sql, out var call))
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(call.Channel) > PgNotifySql.MaxChannelBytes)
        {
            await writer.WriteErrorResponseAsync("22023", "channel name too long", cancellationToken);
            return false;
        }

        if (Encoding.UTF8.GetByteCount(call.Payload) > PgNotifySql.MaxPayloadBytes)
        {
            await writer.WriteErrorResponseAsync("22023", "payload string too long", cancellationToken);
            return false;
        }

        var bus = session.DatabaseInstance.Notifications;
        switch (call.Command)
        {
            case PgNotifyCommand.Listen:
                bus.Listen(session.SessionId, call.Channel);
                await writer.WriteCommandCompleteAsync("LISTEN", cancellationToken);
                return true;
            case PgNotifyCommand.Unlisten:
                bus.Unlisten(session.SessionId, call.Channel);
                await writer.WriteCommandCompleteAsync("UNLISTEN", cancellationToken);
                return true;
            case PgNotifyCommand.UnlistenAll:
                bus.UnlistenAll(session.SessionId);
                await writer.WriteCommandCompleteAsync("UNLISTEN", cancellationToken);
                return true;
            default:
                if (transaction.InTransaction)
                {
                    transaction.QueueNotification(call.Channel, call.Payload);
                }
                else
                {
                    bus.Publish(session.SessionId.GetHashCode(), call.Channel, call.Payload);
                }

                if (!call.ReturnsRows)
                {
                    await writer.WriteCommandCompleteAsync("NOTIFY", cancellationToken);
                    return true;
                }

                var fields = CatalogFields(["pg_notify"], [PgNotifySql.TextOid], formats);
                if (withDescription)
                {
                    await writer.WriteRowDescriptionAsync(fields, cancellationToken);
                }

                await writer.WriteDataRowAsync(
                    [PgValueEncoder.Encode(string.Empty, PgNotifySql.TextOid, (short)fields[0].FormatCode)], cancellationToken);
                await writer.WriteCommandCompleteAsync("SELECT 1", cancellationToken);
                return true;
        }
    }

    /// <summary>Writes rows of text columns, with their RowDescription when <paramref name="withDescription"/> (a simple query's).</summary>
    private static async Task WriteTextRowsAsync(
        BinaryProtocolWriter writer,
        IReadOnlyList<string> columns,
        IReadOnlyList<string?[]> rows,
        IReadOnlyList<short> formats,
        bool withDescription,
        CancellationToken cancellationToken)
    {
        var fields = CatalogFields([.. columns], formats);
        if (withDescription)
        {
            await writer.WriteRowDescriptionAsync(fields, cancellationToken);
        }

        foreach (var row in rows)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (var i = 0; i < columns.Count; i++)
            {
                values[columns[i]] = i < row.Length ? row[i] : null;
            }

            await writer.WriteDataRowAsync(RowCells(values, fields), cancellationToken);
        }
    }

    /// <summary>
    /// Checks that a CREATE POLICY names a table and a discriminator column the session's database has (issue #916):
    /// a table that does not exist is refused with 42P01, a column the table does not have with 42703.
    /// </summary>
    private static async Task<bool> ValidatePolicyTargetAsync(
        ClientSession session,
        PgPolicyCall call,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        await using var connection = await session.DatabaseInstance.GetConnectionAsync(cancellationToken);
        if (!connection.Database.TryGetTable(call.TableName, out _))
        {
            await writer.WriteErrorResponseAsync("42P01", $"relation \"{call.TableName}\" does not exist", cancellationToken);
            return false;
        }

        var columns = connection.Database.GetColumns(call.TableName);
        if (!columns.Any(c => c.Name.Equals(call.DiscriminatorColumn, StringComparison.OrdinalIgnoreCase)))
        {
            await writer.WriteErrorResponseAsync("42703", $"column \"{call.DiscriminatorColumn}\" of relation \"{call.TableName}\" does not exist", cancellationToken);
            return false;
        }

        return true;
    }

    /// <summary>
    /// The tenant a row-level policy compares against (issue #916): the session's <c>app.tenant</c> setting when the
    /// connection set one (<c>SET app.tenant = 'acme'</c>, per transaction with <c>SET LOCAL</c> — what a pooled
    /// PostgreSQL connection sets per transaction), else the tenant the session's JWT gave it.
    /// </summary>
    private static string PolicyTenant(ClientSession session, PgWireTransaction transaction) =>
        transaction.Settings.GetValue(PgPolicySql.TenantSetting) is { Length: > 0 } tenant ? tenant : session.TenantId;

    /// <summary>
    /// Refuses a catalog query that also reads a user table protected by an enforced row-level policy: catalog queries
    /// run through the catalog service instead of the engine's policy-filtered path, so the protected table must not
    /// be readable through a mixed catalog query.
    /// </summary>
    private async Task<bool> RefuseCatalogQueryReadingProtectedTableAsync(
        string sql,
        ClientSession session,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        if (_rowLevelPolicyEngine is null)
        {
            return false;
        }

        var sources = PgCatalogQuery.GetTableSources(sql);
        var hasCatalogSource = false;
        foreach (var source in sources)
        {
            if (PgCatalogService.IsCatalogSource(source))
            {
                hasCatalogSource = true;
                break;
            }
        }

        if (!hasCatalogSource)
        {
            return false;
        }

        var databaseName = session.DatabaseInstance.Configuration.Name;
        foreach (var source in sources)
        {
            if (PgCatalogService.IsCatalogSource(source) ||
                !_rowLevelPolicyEngine.HasEnforcedPolicy(databaseName, source.Name))
            {
                continue;
            }

            await writer.WriteErrorResponseAsync(
                "42501",
                $"row-level security policy forbids reading protected table \"{source.Name}\" through a catalog query",
                cancellationToken);
            return true;
        }

        return false;
    }

    /// <summary>Classifies and authorizes one statement before it can execute or acquire state; writes SQLSTATE 42501 on denial.</summary>
    private async Task<bool> AuthorizeStatementAsync(
        ClientSession session,
        string sql,
        string operation,
        BinaryProtocolWriter writer,
        CancellationToken cancellationToken)
    {
        var classification = PgWireStatementClassifier.Classify(sql);
        var decision = await _statementAuthorizer.AuthorizeAsync(session, classification, operation, cancellationToken).ConfigureAwait(false);
        if (decision.IsAllowed)
        {
            return true;
        }

        await writer.WriteErrorResponseAsync(
            decision.ErrorCode,
            $"permission denied for {classification.Operation.ToLowerInvariant()}",
            cancellationToken);
        return false;
    }

    /// <summary>Applies the row-level write policy to a write that returns rows, writing its denial; <c>true</c> when allowed.</summary>
    private async Task<bool> AllowWriteAsync(ClientSession session, PgWireTransaction transaction, string sql, BinaryProtocolWriter writer, CancellationToken cancellationToken)
    {
        if (_rowLevelPolicyEngine is null)
        {
            return true;
        }

        var decision = _rowLevelPolicyEngine.ValidateWriteStatement(session.DatabaseInstance.Configuration.Name, sql, PolicyTenant(session, transaction));
        if (decision.IsAllowed)
        {
            return true;
        }

        await writer.WriteErrorResponseAsync("42501", decision.DenialReason ?? "Row-level policy denied the write.", cancellationToken);
        return false;
    }

    /// <summary>
    /// The fields of a write's RETURNING list, resolved from its table's schema as the same list selected from the
    /// table would be: Describe reports them without running the write.
    /// </summary>
    private static FieldDescription[] ReturningFields(string sql, SharpCoreDB.Interfaces.IDatabase database, IReadOnlyList<short> formats)
    {
        var tokens = PgWireSql.Significant(sql);
        // The write keyword that owns the RETURNING list: the statement's first token, or — for a CTE that writes
        // (`WITH due AS (…) UPDATE jobs … RETURNING jobs.id`, issue #917) — the top-level UPDATE/INSERT/DELETE.
        var writeAt = tokens.Count > 0 && tokens[0].Is(sql, "WITH") ? PgWireSql.MainWriteWordIndex(sql, tokens) : 0;
        if (writeAt < 0 || writeAt >= tokens.Count)
        {
            return [];
        }

        var nameAt = tokens[writeAt].Is(sql, "UPDATE") ? writeAt + 1 : writeAt + 2;
        if (nameAt < tokens.Count && tokens[nameAt].Is(sql, "ONLY"))
        {
            nameAt++;
        }

        var returning = tokens.FindLastIndex(t => t.Is(sql, "RETURNING"));
        if (nameAt >= tokens.Count || returning < 0 || returning + 1 >= tokens.Count)
        {
            return [];
        }

        // The table as written, with its schema (INSERT INTO "inv"."items" …): its first part alone named no table, so
        // Describe answered NoData and the client stopped at the row Execute then sent.
        var nameEnd = nameAt;
        while (nameEnd + 2 < returning && tokens[nameEnd + 1].Text(sql) == "." &&
               tokens[nameEnd + 2].Kind is PgTokenKind.Word or PgTokenKind.QuotedName)
        {
            nameEnd += 2;
        }

        var list = sql[tokens[returning + 1].Start..].Trim().TrimEnd(';');
        var table = sql[tokens[nameAt].Start..(tokens[nameEnd].Start + tokens[nameEnd].Length)];
        var select = $"SELECT {list} FROM {table}";
        return ResultFields(select, database, [], formats);
    }

    /// <summary>
    /// Whether Describe learns a statement's columns by running it: a SELECT, or a WITH that only reads. Execute sends a
    /// WITH's rows, so a Describe that answered NoData for it left the client reading rows it was not told of.
    /// </summary>
    private static bool IsDescribedByRunning(string sql) =>
        sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
        || (sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase) && PgWireSql.WriteCommand(sql) is null);

    private static bool IsRowReturningStatement(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        return sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("SHOW", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildCommandTag(string sql, int rowsAffected)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return "EMPTYQUERY";
        }

        if (sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("SHOW", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("EXPLAIN", StringComparison.OrdinalIgnoreCase))
        {
            return $"SELECT {rowsAffected}";
        }

        if (sql.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            return $"INSERT 0 {rowsAffected}";
        }

        if (sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            return $"UPDATE {rowsAffected}";
        }

        if (sql.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return $"DELETE {rowsAffected}";
        }

        if (StartsWithKeywordPair(sql, "CREATE", "TABLE"))
        {
            return "CREATE TABLE";
        }

        if (StartsWithKeywordPair(sql, "CREATE", "INDEX"))
        {
            return "CREATE INDEX";
        }

        if (StartsWithKeywordPair(sql, "DROP", "TABLE"))
        {
            return "DROP TABLE";
        }

        if (StartsWithKeywordPair(sql, "DROP", "INDEX"))
        {
            return "DROP INDEX";
        }

        if (StartsWithKeywordPair(sql, "ALTER", "TABLE"))
        {
            return "ALTER TABLE";
        }

        if (sql.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)
            || sql.StartsWith("START TRANSACTION", StringComparison.OrdinalIgnoreCase))
        {
            return "BEGIN";
        }

        if (sql.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase))
        {
            return "COMMIT";
        }

        if (sql.StartsWith(RollbackCommand, StringComparison.OrdinalIgnoreCase))
        {
            return RollbackCommand;
        }

        if (sql.StartsWith("SET", StringComparison.OrdinalIgnoreCase))
        {
            return "SET";
        }

        return "OK";
    }

    /// <summary>
    /// Matches two SQL keywords separated by any whitespace (two spaces, a tab, a newline), case-insensitively, with
    /// both keywords ending at a word boundary — the same rule the engine's DDL dispatch uses (issue #1166).
    /// </summary>
    private static bool StartsWithKeywordPair(string sql, string first, string second)
    {
        var text = sql.AsSpan().TrimStart();
        if (text.Length < first.Length || !text[..first.Length].Equals(first, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (first.Length < text.Length && !char.IsWhiteSpace(text[first.Length]))
        {
            return false;
        }

        int afterFirst = first.Length;
        while (afterFirst < text.Length && char.IsWhiteSpace(text[afterFirst]))
        {
            afterFirst++;
        }

        text = text[afterFirst..];
        if (text.Length < second.Length || !text[..second.Length].Equals(second, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == second.Length
            || char.IsWhiteSpace(text[second.Length])
            || text[second.Length] is '(' or ';';
    }

    private static string GetMessageName(char messageType) => messageType switch
    {
        'Q' => "Query",
        'P' => "Parse",
        'B' => "Bind",
        'E' => "Execute",
        'C' => "Close",
        'D' => "Describe",
        'S' => "Sync",
        'X' => "Terminate",
        _ => "Unknown",
    };

    /// <summary>
    /// Reads a null-terminated string from a stream.
    /// </summary>
    private static ValueTask<string> ReadNullTerminatedStringAsync(Stream stream)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128);
        var count = 0;

        try
        {
            while (true)
            {
                var value = stream.ReadByte();
                if (value <= 0)
                {
                    break;
                }

                if (count == buffer.Length)
                {
                    var expanded = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, expanded, 0, buffer.Length);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = expanded;
                }

                buffer[count++] = (byte)value;
            }

            if (count == 0)
            {
                return ValueTask.FromResult(string.Empty);
            }

            return ValueTask.FromResult(Encoding.UTF8.GetString(buffer, 0, count));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
    /// <summary>Reads a big-endian Int16 from the message stream.</summary>
    private static short ReadInt16(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[2];
        stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt16BigEndian(buffer);
    }

    /// <summary>Reads a big-endian Int32 from the message stream.</summary>
    private static int ReadInt32(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[4];
        stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }

    /// <summary>
    /// Converts PostgreSQL-style '$1' parameter markers (extended query protocol) to
    /// SharpCoreDB '?' positional placeholders, ignoring '$' inside string literals.
    /// </summary>
    /// <param name="sql">The statement as the client wrote it.</param>
    /// <param name="parameterCount">The highest marker's number: how many parameters the statement takes.</param>
    private static string TranslateDollarParameters(string sql, out int parameterCount)
    {
        parameterCount = 0;
        if (string.IsNullOrEmpty(sql) || sql.IndexOf('$') < 0)
        {
            return sql;
        }

        var sb = new StringBuilder(sql.Length);

        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];

            // A quoted literal is copied verbatim and never translated. SqlLiteralScanner is the single quote
            // definition (a doubled quote is one quote and does not close the literal; a backslash is data), so a
            // '$1' inside a value stays text here — the previous form exited the literal at the first quote it saw
            // after a doubled one and rewrote it.
            if (c is '\'' or '"')
            {
                int closing = SqlLiteralScanner.FindClosingQuote(sql, i, out _);
                if (closing < 0)
                {
                    sb.Append(sql, i, sql.Length - i);  // unterminated literal: take the rest as written
                    break;
                }

                sb.Append(sql, i, closing - i + 1);
                i = closing + 1;
                continue;
            }

            if (c == '$' && i + 1 < sql.Length && char.IsDigit(sql[i + 1]))
            {
                // Skip '$' and all following digits; emit a single '?'.
                i++;
                var number = 0;
                while (i < sql.Length && char.IsDigit(sql[i]))
                {
                    number = Math.Min((number * 10) + (sql[i] - '0'), ushort.MaxValue);
                    i++;
                }

                parameterCount = Math.Max(parameterCount, number);

                sb.Append('?');
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }


    /// <summary>
    /// Maps .NET types to PostgreSQL type IDs.
    /// </summary>
    private static int GetPostgreSqlTypeId(Type type)
    {
        if (type == typeof(int)) return 23;      // int4
        if (type == typeof(long)) return 20;     // int8
        if (type == typeof(double) || type == typeof(float)) return 701;  // float8
        if (type == typeof(decimal)) return 1700; // numeric
        if (type == typeof(string)) return 25;   // text
        if (type == typeof(byte[])) return 17;   // bytea
        if (type == typeof(bool)) return 16;     // bool
        if (type == typeof(DateTime)) return 1114; // timestamp
        if (type == typeof(Guid)) return 2950;   // uuid
        return 25; // text as fallback
    }

    /// <summary>
    /// Extracts the target table name from a SELECT statement for row-level policy lookup.
    /// </summary>
    private static string? ExtractSelectTable(string sql)
    {
        var upper = sql.Trim().ToUpperInvariant();
        var fromIdx = upper.IndexOf(" FROM ", StringComparison.Ordinal);
        if (fromIdx < 0)
        {
            return null;
        }

        var afterFrom = sql.Trim()[(fromIdx + 6)..].TrimStart();
        var endIdx = afterFrom.IndexOfAny([' ', ';', '\r', '\n', ',']);
        var tableName = endIdx > 0 ? afterFrom[..endIdx] : afterFrom;
        return tableName.Trim('"', '`', '[', ']', ';');
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Cleanup resources if needed
        await Task.CompletedTask;
    }
}

/// <summary>
/// Represents a PostgreSQL startup message.
/// </summary>
public sealed class StartupMessage
{
    /// <summary>Protocol version.</summary>
    public required int ProtocolVersion { get; init; }

    /// <summary>Connection parameters.</summary>
    public required Dictionary<string, string> Parameters { get; init; }

    /// <summary>Target database name.</summary>
    public required string Database { get; init; }

    /// <summary>User name.</summary>
    public required string User { get; init; }
}

/// <summary>
/// PostgreSQL protocol message reader.
/// </summary>
public sealed class BinaryProtocolReader(Stream stream) : IDisposable
{
    private readonly Stream _stream = stream;

    /// <summary>Gets the underlying stream.</summary>
    public Stream Stream => _stream;

    /// <summary>
    /// Reads a protocol message.
    /// </summary>
    public Task<ProtocolMessage?> ReadMessageAsync(CancellationToken cancellationToken = default)
        => ReadMessageAsync(maxPayloadLength: int.MaxValue, cancellationToken);

    /// <summary>
    /// Reads a protocol message whose payload may not exceed <paramref name="maxPayloadLength"/> bytes. The length
    /// is validated before the payload is allocated, which keeps pre-authentication reads strictly bounded.
    /// </summary>
    public async Task<ProtocolMessage?> ReadMessageAsync(int maxPayloadLength, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadLength);

        // Read message type (1 byte)
        var typeBuffer = new byte[1];
        var bytesRead = await ReadFromSocketAsync(typeBuffer, cancellationToken);
        if (bytesRead == 0)
        {
            return null; // Connection closed
        }

        // Read message length (4 bytes, big-endian)
        var lengthBuffer = new byte[4];
        await ReadExactlyFromSocketAsync(lengthBuffer, cancellationToken);
        var encodedLength = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
        if (encodedLength < 4)
        {
            throw new InvalidDataException($"Invalid PostgreSQL message length: {encodedLength}.");
        }

        var length = encodedLength - 4; // Length includes itself
        if (length > maxPayloadLength)
        {
            throw new InvalidDataException(
                $"PostgreSQL message payload length {length} exceeds the allowed maximum of {maxPayloadLength} bytes.");
        }

        // Read payload
        var payload = new byte[length];
        if (length > 0)
        {
            await ReadExactlyFromSocketAsync(payload, cancellationToken);
        }

        return new ProtocolMessage
        {
            Type = typeBuffer[0],
            Length = length + 4,
            Payload = payload
        };
    }

    /// <summary>
    /// Reads from the socket, reporting a socket that was closed under the read as the disconnect it is.
    /// <para>
    /// On Windows a <see cref="NetworkStream"/> whose socket is closed while a read is pending reports a
    /// <see cref="NullReferenceException"/> — its internal socket field is cleared by <c>Dispose</c> — instead of the
    /// <see cref="ObjectDisposedException"/> the platform documents (issue #701: the handler logged
    /// "Binary protocol error … NullReferenceException" at the resume point of this read, and counted a failed request,
    /// for an ordinary client that went away). A socket read has no other way to produce a
    /// <see cref="NullReferenceException"/>, so it is mapped to <see cref="ObjectDisposedException"/>, which
    /// <see cref="IsClientDisconnect"/> already treats as a disconnect.
    /// </para>
    /// </summary>
    /// <param name="buffer">The destination buffer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of bytes read; 0 when the peer closed the connection.</returns>
    private async ValueTask<int> ReadFromSocketAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await _stream.ReadAsync(buffer, cancellationToken);
        }
        catch (NullReferenceException ex)
        {
            throw new ObjectDisposedException(nameof(BinaryProtocolReader), ex);
        }
    }

    /// <summary>
    /// Reads <paramref name="buffer"/> in full through <see cref="ReadFromSocketAsync"/>, with the semantics of
    /// <see cref="Stream.ReadExactlyAsync(Memory{byte}, CancellationToken)"/>: a peer that closes mid-message raises
    /// <see cref="EndOfStreamException"/>.
    /// </summary>
    /// <param name="buffer">The destination buffer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async ValueTask ReadExactlyFromSocketAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await ReadFromSocketAsync(buffer[offset..], cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException("The connection closed in the middle of a protocol message.");
            }

            offset += read;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Don't dispose the stream here as it's owned by the caller
    }
}

/// <summary>
/// PostgreSQL protocol message writer.
/// </summary>
public sealed class BinaryProtocolWriter(Stream stream) : IDisposable
{
    private readonly Stream _stream = stream;
    private readonly SemaphoreSlim _exclusive = new(1, 1);

    /// <summary>
    /// Runs <paramref name="action"/> with the writer to itself (issue #915): the message loop holds it for the whole
    /// handling of one protocol message and the notification pump takes it for one NotificationResponse, so
    /// asynchronous output never interleaves with a response.
    /// </summary>
    /// <param name="action">What writes to the stream.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RunExclusiveAsync(Func<Task> action, CancellationToken cancellationToken = default)
    {
        await _exclusive.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _exclusive.Release();
        }
    }

    /// <summary>
    /// Writes a notification response: the notifying backend's process id, the channel and the payload (issue #915).
    /// </summary>
    public async Task WriteNotificationResponseAsync(int processId, string channel, string payload, CancellationToken cancellationToken = default)
    {
        var pid = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(pid, processId);
        var payloadBytes = pid
            .Concat(Encoding.UTF8.GetBytes(channel + '\0'))
            .Concat(Encoding.UTF8.GetBytes(payload + '\0'))
            .ToArray();
        await WriteMessageAsync((byte)'A', payloadBytes, cancellationToken);
    }

    /// <summary>
    /// Writes an authentication OK message.
    /// </summary>
    public async Task WriteAuthenticationOkAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'R', [0, 0, 0, 0], cancellationToken); // Auth type 0 = OK
    }

    /// <summary>
    /// Writes a cleartext password challenge. The handler sends this only after TLS has been established.
    /// </summary>
    public async Task WriteAuthenticationCleartextPasswordAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'R', [0, 0, 0, 3], cancellationToken); // Auth type 3 = cleartext password
    }

    /// <summary>Writes AuthenticationSASL (auth type 10) with the offered SASL mechanisms.</summary>
    public async Task WriteAuthenticationSaslAsync(
        IReadOnlyList<string> mechanisms,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mechanisms);

        using var payload = new MemoryStream();
        payload.Write([0, 0, 0, 10]);
        foreach (var mechanism in mechanisms)
        {
            var bytes = Encoding.UTF8.GetBytes(mechanism);
            payload.Write(bytes);
            payload.WriteByte(0);
        }

        payload.WriteByte(0);
        await WriteMessageAsync((byte)'R', payload.ToArray(), cancellationToken);
    }

    /// <summary>Writes AuthenticationSASLContinue (auth type 11) with the server-first SCRAM message.</summary>
    public async Task WriteAuthenticationSaslContinueAsync(
        string serverFirstMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverFirstMessage);
        var messageBytes = Encoding.UTF8.GetBytes(serverFirstMessage);
        var payload = new byte[4 + messageBytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), 11);
        messageBytes.CopyTo(payload.AsSpan(4));
        await WriteMessageAsync((byte)'R', payload, cancellationToken);
    }

    /// <summary>Writes AuthenticationSASLFinal (auth type 12) with the server-final SCRAM message.</summary>
    public async Task WriteAuthenticationSaslFinalAsync(
        string serverFinalMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serverFinalMessage);
        var messageBytes = Encoding.UTF8.GetBytes(serverFinalMessage);
        var payload = new byte[4 + messageBytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), 12);
        messageBytes.CopyTo(payload.AsSpan(4));
        await WriteMessageAsync((byte)'R', payload, cancellationToken);
    }

    /// <summary>
    /// Writes a parameter status message.
    /// </summary>
    public async Task WriteParameterStatusAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + '\0');
        var valueBytes = Encoding.UTF8.GetBytes(value + '\0');
        var payload = nameBytes.Concat(valueBytes).ToArray();
        await WriteMessageAsync((byte)'S', payload, cancellationToken);
    }

    /// <summary>
    /// Writes backend key data.
    /// </summary>
    public async Task WriteBackendKeyDataAsync(int processId, int secretKey, CancellationToken cancellationToken = default)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(0, 4), processId);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4, 4), secretKey);
        await WriteMessageAsync((byte)'K', payload, cancellationToken);
    }

    /// <summary>
    /// Writes a ready for query message.
    /// </summary>
    public async Task WriteReadyForQueryAsync(char status, CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'Z', new byte[] { (byte)status }, cancellationToken);
    }

    /// <summary>
    /// Writes a row description message.
    /// </summary>
    public async Task WriteRowDescriptionAsync(FieldDescription[] fields, CancellationToken cancellationToken = default)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[4];
        BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)fields.Length);
        await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);

        foreach (var field in fields)
        {
            memory.Write(Encoding.UTF8.GetBytes(field.Name + '\0'));
            BinaryPrimitives.WriteInt32BigEndian(buffer, field.TableId);
            await memory.WriteAsync(buffer.AsMemory(0, 4), cancellationToken);
            BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)field.ColumnId);
            await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);
            BinaryPrimitives.WriteInt32BigEndian(buffer, field.DataTypeId);
            await memory.WriteAsync(buffer.AsMemory(0, 4), cancellationToken);
            BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)field.DataTypeSize);
            await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);
            BinaryPrimitives.WriteInt32BigEndian(buffer, field.TypeModifier);
            await memory.WriteAsync(buffer.AsMemory(0, 4), cancellationToken);
            BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)field.FormatCode);
            await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);
        }

        await WriteMessageAsync((byte)'T', memory.ToArray(), cancellationToken);
    }

    /// <summary>
    /// Writes a data row message. A <see langword="null"/> cell is SQL NULL, sent as length -1 with no bytes.
    /// </summary>
    public async Task WriteDataRowAsync(IReadOnlyList<byte[]?> values, CancellationToken cancellationToken = default)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[4];
        BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)values.Count);
        await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);

        foreach (var value in values)
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer, value?.Length ?? -1);
            await memory.WriteAsync(buffer.AsMemory(0, 4), cancellationToken);
            if (value is not null)
            {
                await memory.WriteAsync(value.AsMemory(), cancellationToken);
            }
        }

        await WriteMessageAsync((byte)'D', memory.ToArray(), cancellationToken);
    }

    /// <summary>
    /// Writes a command complete message using a fully formatted PostgreSQL command tag.
    /// </summary>
    public async Task WriteCommandCompleteAsync(string commandTag, CancellationToken cancellationToken = default)
    {
        var payload = Encoding.UTF8.GetBytes(commandTag + '\0');
        await WriteMessageAsync((byte)'C', payload, cancellationToken);
    }

    /// <summary>
    /// Writes a command complete message.
    /// </summary>
    public async Task WriteCommandCompleteAsync(string command, int rowsAffected, CancellationToken cancellationToken = default)
    {
        await WriteCommandCompleteAsync($"{command} {rowsAffected}", cancellationToken);
    }

    /// <summary>
    /// Gets or sets a value indicating whether an ErrorResponse was written since it was last cleared; the handler
    /// reads it after each extended-protocol message.
    /// </summary>
    public bool ErrorSent { get; set; }

    /// <summary>
    /// Writes a notice response message: a NOTICE the server has to say about a statement that ran, besides its rows
    /// and its command tag (issue #912). PostgreSQL 16 sends the localized (<c>S</c>) and non-localized (<c>V</c>)
    /// severity, a SQLSTATE (<c>C</c>) and the message (<c>M</c>).
    /// </summary>
    public async Task WriteNoticeResponseAsync(string message, CancellationToken cancellationToken = default)
    {
        var payload = new[] { (byte)'S' }
            .Concat(Encoding.UTF8.GetBytes("NOTICE\0"))
            .Concat([(byte)'V'])
            .Concat(Encoding.UTF8.GetBytes("NOTICE\0"))
            .Concat([(byte)'C'])
            .Concat(Encoding.UTF8.GetBytes("00000\0"))
            .Concat([(byte)'M'])
            .Concat(Encoding.UTF8.GetBytes(message + '\0'))
            .Concat([(byte)'\0'])
            .ToArray();

        await WriteMessageAsync((byte)'N', payload, cancellationToken);
    }

    /// <summary>
    /// Writes an error response message with ERROR severity.
    /// </summary>
    public async Task WriteErrorResponseAsync(string code, string message, CancellationToken cancellationToken = default)
    {
        await WriteErrorResponseCoreAsync("ERROR", code, message, cancellationToken);
    }

    /// <summary>
    /// Writes a fatal error response message. Connection should be closed after this.
    /// </summary>
    public async Task WriteFatalErrorResponseAsync(string code, string message, CancellationToken cancellationToken = default)
    {
        await WriteErrorResponseCoreAsync("FATAL", code, message, cancellationToken);
    }

    /// <summary>
    /// Core error response writer. Includes severity ('S'), SQLSTATE code ('C'), and message ('M') fields.
    /// </summary>
    private async Task WriteErrorResponseCoreAsync(string severity, string code, string message, CancellationToken cancellationToken)
    {
        ErrorSent = true;
        var payload = new[] { (byte)'S' }
            .Concat(Encoding.UTF8.GetBytes(severity + '\0'))
            .Concat([(byte)'C'])
            .Concat(Encoding.UTF8.GetBytes(code + '\0'))
            .Concat([(byte)'M'])
            .Concat(Encoding.UTF8.GetBytes(message + '\0'))
            .Concat([(byte)'\0'])
            .ToArray();

        await WriteMessageAsync((byte)'E', payload, cancellationToken);
    }

    /// <summary>
    /// Writes a parse complete message.
    /// </summary>
    public async Task WriteParseCompleteAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'1', Array.Empty<byte>(), cancellationToken);
    }

    /// <summary>
    /// Writes a bind complete message.
    /// </summary>
    public async Task WriteBindCompleteAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'2', [], cancellationToken);
    }

    /// <summary>
    /// Writes a close complete message.
    /// </summary>
    public async Task WriteCloseCompleteAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'3', [], cancellationToken);
    }

    /// <summary>
    /// Writes a no data message.
    /// </summary>
    public async Task WriteNoDataAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'n', [], cancellationToken);
    }

    /// <summary>
    /// Writes an empty query response: a simple query whose text held no statement.
    /// </summary>
    public async Task WriteEmptyQueryResponseAsync(CancellationToken cancellationToken = default)
    {
        await WriteMessageAsync((byte)'I', [], cancellationToken);
    }

    /// <summary>
    /// Writes a parameter description message.
    /// </summary>
    public async Task WriteParameterDescriptionAsync(int[] typeIds, CancellationToken cancellationToken = default)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[4];
        BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(0, 2), (short)typeIds.Length);
        await memory.WriteAsync(buffer.AsMemory(0, 2), cancellationToken);

        foreach (var typeId in typeIds)
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer, typeId);
            await memory.WriteAsync(buffer.AsMemory(0, 4), cancellationToken);
        }

        await WriteMessageAsync((byte)'t', memory.ToArray(), cancellationToken);
    }

    /// <summary>
    /// Writes a protocol message.
    /// </summary>
    private async Task WriteMessageAsync(byte type, byte[] payload, CancellationToken cancellationToken = default)
    {
        var length = payload.Length + 4; // +4 for length field
        var lengthBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, length);

        await _stream.WriteAsync(new byte[] { type }, cancellationToken);
        await _stream.WriteAsync(lengthBytes, cancellationToken);
        if (payload.Length > 0)
        {
            await _stream.WriteAsync(payload, cancellationToken);
        }
        await _stream.FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Don't dispose the stream here as it's owned by the caller
    }
}

/// <summary>
/// Represents a PostgreSQL protocol message.
/// </summary>
public sealed class ProtocolMessage
{
    /// <summary>Message type.</summary>
    public required byte Type { get; init; }

    /// <summary>Total message length.</summary>
    public required int Length { get; init; }

    /// <summary>Message payload.</summary>
    public required byte[] Payload { get; init; }
}

/// <summary>
/// Describes a field in a row description.
/// </summary>
public sealed class FieldDescription
{
    /// <summary>Field name.</summary>
    public required string Name { get; init; }

    /// <summary>Table ID.</summary>
    public required int TableId { get; init; }

    /// <summary>Column ID.</summary>
    public required int ColumnId { get; init; }

    /// <summary>Data type ID.</summary>
    public required int DataTypeId { get; init; }

    /// <summary>Data type size.</summary>
    public required int DataTypeSize { get; init; }

    /// <summary>Type modifier.</summary>
    public required int TypeModifier { get; init; }

    /// <summary>Format code (0 = text, 1 = binary).</summary>
    public required int FormatCode { get; init; }
}

/// <summary>
/// Tracks a prepared statement/portal pair for the extended query protocol.
/// </summary>
internal sealed class PreparedPortal(string sql)
{
    /// <summary>The original SQL text.</summary>
    public string Sql { get; } = sql;

    /// <summary>The parameters' type OIDs as Parse gave them (0 where it left one to the server).</summary>
    public int[] ParameterTypeOids { get; init; } = [];

    /// <summary>Whether the last Bind of the statement failed, so its portal does not exist.</summary>
    public bool BindFailed { get; set; }

    /// <summary>How many parameters the statement takes: its highest <c>$n</c>, or more when Parse typed more.</summary>
    public int ParameterCount { get; init; }

    /// <summary>
    /// The parameter types Describe reports: the type Parse gave each, or text (25) where it gave none.
    /// </summary>
    public int[] DescribedParameterTypes()
        => [.. Enumerable.Range(0, ParameterCount).Select(i => i < ParameterTypeOids.Length && ParameterTypeOids[i] != 0 ? ParameterTypeOids[i] : 25)];

    /// <summary>Portal name set during Bind. Null until bound.</summary>
    public string? BoundPortalName { get; set; }

    /// <summary>Parameter values bound during Bind, keyed by '0'..'N-1'. Null until bound.</summary>
    public Dictionary<string, object?>? Parameters { get; set; }

    /// <summary>
    /// The result format codes Bind asked for: none (every column text), one (every column) or one per column.
    /// </summary>
    public IReadOnlyList<short> ResultFormats { get; set; } = [];

    /// <summary>
    /// The rows Describe read to learn the portal's columns, kept for its Execute so the SELECT runs once. Null until
    /// Describe runs it, and again after a Bind or any other statement of the session.
    /// </summary>
    public List<Dictionary<string, object>>? DescribedRows { get; set; }

    /// <summary>
    /// The column types Describe of the statement (<c>'S'</c>) reported, which a client decodes every later Execute of
    /// the statement with. Null until the statement is described.
    /// </summary>
    public int[]? StatementTypeOids { get; set; }
}
