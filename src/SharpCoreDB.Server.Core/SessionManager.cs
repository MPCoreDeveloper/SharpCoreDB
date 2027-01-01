// <copyright file="SessionManager.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;
using System.Collections.Concurrent;
using System.Security.Claims;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Manages client sessions and authentication.
/// Tracks active connections and enforces security policies.
/// C# 15: Uses primary constructor and collection expressions.
/// </summary>
public sealed class SessionManager(
    DatabaseRegistry databaseRegistry,
    TenantQuotaEnforcementService tenantQuotaEnforcementService,
    ILogger<SessionManager> logger,
    DatabaseGrantsRepository? databaseGrantsRepository = null,
    DatabaseAuthorizationService? databaseAuthorizationService = null,
    MetricsCollector? metricsCollector = null)
{
    private readonly DatabaseRegistry _databaseRegistry = databaseRegistry;
    private readonly TenantQuotaEnforcementService _tenantQuotaEnforcementService = tenantQuotaEnforcementService;
    private readonly DatabaseAuthorizationService? _databaseAuthorizationService = databaseAuthorizationService;
    private readonly MetricsCollector? _metricsCollector = metricsCollector;
    private readonly ILogger<SessionManager> _logger = logger;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
    private readonly Lock _sessionLock = new();

    /// <summary>
    /// Gets the number of active sessions.
    /// </summary>
    public int ActiveSessionCount => _sessions.Count;

    /// <summary>
    /// Creates a new client session.
    /// </summary>
    /// <param name="databaseName">Target database name.</param>
    /// <param name="userName">Client username.</param>
    /// <param name="clientAddress">Client network address.</param>
    /// <param name="role">Authenticated user role.</param>
    /// <param name="tenantId">Tenant identifier for quota evaluation.</param>
    /// <param name="principal">Validated JWT claims principal for scope enforcement (optional).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="sessionId">
    /// Optional pre-allocated session identifier. The gRPC <c>Connect</c> handler mints its JWT before the
    /// session exists (the token embeds the session id), so it passes that same id here — otherwise the
    /// token would name a session nothing ever created.
    /// </param>
    /// <returns>New client session.</returns>
    public async Task<ClientSession> CreateSessionAsync(
        string databaseName,
        string? userName,
        string clientAddress,
        DatabaseRole role = DatabaseRole.Reader,
        string tenantId = "default",
        System.Security.Claims.ClaimsPrincipal? principal = null,
        CancellationToken cancellationToken = default,
        string? sessionId = null,
        SqlDialectKind? dialect = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var database = _databaseRegistry.GetDatabase(databaseName);
        if (database == null)
        {
            throw new ArgumentException($"Database '{databaseName}' not found", nameof(databaseName));
        }

        SqlDialectKind sessionDialect = dialect ?? database.Configuration.Dialect;
        SharpCoreDB.Services.DialectProfile.EnsureImplemented(sessionDialect);

        // Enforce JWT claims scope if principal is provided
        if (principal is not null && role != DatabaseRole.Admin)
        {
            var scopeVersion = principal.GetScopeVersion();
            if (!string.IsNullOrWhiteSpace(scopeVersion))
            {
                if (!principal.HasDatabaseAccess(databaseName))
                {
                    _metricsCollector?.RecordFailedRequest("session/create", "JWT_SCOPE_DENIED");
                    _logger.LogWarning(
                        "Session creation denied by JWT scope for user '{User}' tenant '{TenantId}' database '{Database}' (scope_version={ScopeVersion})",
                        LogText.OneLine(userName),
                        LogText.OneLine(tenantId),
                        LogText.OneLine(databaseName),
                        scopeVersion);

                    throw new UnauthorizedAccessException("JWT_SCOPE_DENIED: database is not in token's allowed_databases claim.");
                }

                var requiredPermission = DatabasePermission.Connect;
                if (!principal.HasDatabasePermission(requiredPermission))
                {
                    _metricsCollector?.RecordFailedRequest("session/create", "JWT_PERMISSION_DENIED");
                    _logger.LogWarning(
                        "Session creation denied by JWT permission for user '{User}' tenant '{TenantId}' database '{Database}' (required={Required})",
                        LogText.OneLine(userName),
                        LogText.OneLine(tenantId),
                        LogText.OneLine(databaseName),
                        requiredPermission);

                    throw new UnauthorizedAccessException("JWT_PERMISSION_DENIED: token does not have CONNECT permission.");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(userName) &&
            _databaseAuthorizationService is not null)
        {
            var isAllowed = await _databaseAuthorizationService
                .AuthorizeSessionOperationAsync(
                    tenantId,
                    databaseName,
                    userName,
                    DatabasePermission.Connect,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!isAllowed)
            {
                _metricsCollector?.RecordFailedRequest("session/create", "DATABASE_GRANT_DENIED");
                _logger.LogWarning(
                    "Session creation denied by grants for user '{User}' tenant '{TenantId}' database '{Database}'",
                    LogText.OneLine(userName),
                    LogText.OneLine(tenantId),
                    LogText.OneLine(databaseName));

                throw new UnauthorizedAccessException("DATABASE_GRANT_DENIED: principal is not granted CONNECT on the requested database.");
            }
        }

        var tenantSessionCount = _sessions.Values.Count(s => string.Equals(s.TenantId, tenantId, StringComparison.Ordinal));
        await _tenantQuotaEnforcementService
            .EnsureSessionQuotaAsync(tenantId, tenantSessionCount, cancellationToken)
            .ConfigureAwait(false);

        var newSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? Guid.NewGuid().ToString()
            : sessionId;
        var session = new ClientSession(newSessionId, database, userName, clientAddress, DateTimeOffset.UtcNow, role, tenantId, sessionDialect, principal);

        if (!_sessions.TryAdd(newSessionId, session))
        {
            throw new InvalidOperationException($"Session ID collision: {newSessionId}");
        }

        _logger.LogInformation(
            "Created session {SessionId} for user '{User}' tenant '{TenantId}' (role={Role}) from {ClientAddress} to database '{Database}'",
            LogText.OneLine(newSessionId),
            LogText.OneLine(userName ?? "anonymous"),
            LogText.OneLine(tenantId),
            role,
            LogText.OneLine(clientAddress),
            LogText.OneLine(databaseName));

        _metricsCollector?.RecordSuccessfulRequest("session/create", 0, 0, 0, 0);

        return session;
    }

    /// <summary>
    /// Gets an existing session by ID.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Client session or null if not found.</returns>
    public Task<ClientSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        if (_sessions.TryGetValue(sessionId, out var session))
        {
            // Update last activity
            session.LastActivity = DateTimeOffset.UtcNow;
            return Task.FromResult<ClientSession?>(session);
        }

        return Task.FromResult<ClientSession?>(null);
    }

    /// <summary>
    /// Removes a session, releasing any storage transaction it still holds.
    /// <para>
    /// Issue #563: the storage transaction lives on the shared <c>Database</c>, not on the session, so
    /// dropping a session without rolling that transaction back left the whole server process in batch mode
    /// and made every later <c>BeginTransaction</c> fail with <c>"Batch update already active."</c>. Only the
    /// explicit <c>Disconnect</c> RPC used to roll back. Every removal path (disconnect, 30-minute expiry,
    /// quota cleanup, REST) funnels through this method, so the rollback belongs here — <c>Disconnect</c> is
    /// a thin caller.
    /// </para>
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RemoveSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return;
        }

        _logger.LogInformation("Removed session {SessionId} for user '{User}'",
            LogText.OneLine(sessionId), LogText.OneLine(session.UserName ?? "anonymous"));

        // Requirement R-CW: a session's open MVCC transaction ends with the session — rolled back, so no version of a
        // vanished session stays live and its row claims are released for the next writer.
        if (session.MvccTransaction is not null)
        {
            try
            {
                Transactions.MvccSessionTransactions.End(session, commit: false);
            }
            catch (Exception ex)
            {
                // The session is already gone; a rollback failure must not resurrect it or hide the removal.
                _logger.LogWarning(
                    ex,
                    "Rollback of the active MVCC transaction failed while removing session {SessionId}",
                    LogText.OneLine(sessionId));
            }
        }

        // GHSA-3hcr-9fw7-824h: roll back on removal only what this session owns. A session that began a transaction but
        // never wrote owns nothing (`HasActiveTransaction` true, but neither `StorageTransactionOpen` nor the gate). Rolling
        // the shared storage transaction back then would silently discard another session's uncommitted — and later
        // committed — writes, whose commit still reported success. `EndTransactionAsync` already guards on ownership;
        // mirror that check here.
        if (session.HasActiveTransaction &&
            (session.StorageTransactionOpen || session.DatabaseInstance.TransactionGate.IsOwner(sessionId)))
        {
            try
            {
                // RollbackStorageTransaction is idempotent: it returns early when no transaction is open, so
                // calling it here can never turn a clean removal into a failure.
                await using var connection = await session.DatabaseInstance
                    .GetConnectionAsync(cancellationToken)
                    .ConfigureAwait(false);
                connection.Database.RollbackStorageTransaction();
            }
            catch (Exception ex)
            {
                // The session is already gone; a rollback failure must not resurrect it or hide the removal.
                // Log it and continue — a later removal of another session still rolls the engine back.
                _logger.LogWarning(
                    ex,
                    "Rollback of the active transaction failed while removing session {SessionId}",
                    LogText.OneLine(sessionId));
            }
        }

        session.ActiveTransactionId = null;

        // Issue #564: a session that owned the database's storage transaction must release the gate so the next
        // writer is not blocked until the gate times out.
        session.DatabaseInstance.TransactionGate.ReleaseOwnership(sessionId);

        // Issue #914: no advisory lock may outlive its session — the held ones (either scope) are freed here, so a
        // client that vanished holds nothing and the next session's lock or try answers at once.
        session.DatabaseInstance.AdvisoryLocks.ReleaseSession(sessionId);

        // Requirement R-CW (R6): nor may a row lock (SELECT … FOR UPDATE) outlive the session that held it.
        session.DatabaseInstance.RowLocks.ReleaseSession(sessionId);

        // Issue #915: a session's LISTEN subscriptions end with the session — nothing is queued for a session that is
        // gone, whatever path removed it.
        session.DatabaseInstance.Notifications.RemoveSession(sessionId);

        // Epic #1230: change-notification subscriptions and pending captured changes are session-scoped too.
        session.DatabaseInstance.Changes.RemoveSession(sessionId);
        session.PendingChanges = null;

        // Issue #613: discard any buffered INSERTs and reset the materialised flag.
        session.PendingInserts = null;
        session.StorageTransactionOpen = false;
    }

    /// <summary>
    /// Validates session authentication and RBAC permissions.
    /// </summary>
    /// <param name="sessionId">Session identifier.</param>
    /// <param name="requiredPermission">Required permission.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if session is valid and has the required permission.</returns>
    public async Task<bool> ValidateSessionAsync(
        string sessionId,
        Permission requiredPermission = Permission.Read,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionAsync(sessionId, cancellationToken);
        if (session == null)
        {
            return false;
        }

        // Check session timeout (30 minutes default)
        if (DateTimeOffset.UtcNow - session.LastActivity > TimeSpan.FromMinutes(30))
        {
            await RemoveSessionAsync(sessionId, cancellationToken);
            return false;
        }

        return RbacService.HasPermission(session.Role, requiredPermission);
    }

    /// <summary>
    /// Gets all active sessions for monitoring.
    /// </summary>
    /// <returns>Collection of active sessions.</returns>
    public IReadOnlyCollection<ClientSession> GetActiveSessions()
    {
        return _sessions.Values.ToArray();
    }

    /// <summary>
    /// Cleans up expired sessions.
    /// </summary>
    /// <param name="maxAge">Maximum session age.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task CleanupExpiredSessionsAsync(
        TimeSpan maxAge = default,
        CancellationToken cancellationToken = default)
    {
        if (maxAge == default)
        {
            maxAge = TimeSpan.FromMinutes(30);
        }

        var expiredSessions = new List<string>();
        var now = DateTimeOffset.UtcNow;

        foreach (var (sessionId, session) in _sessions)
        {
            if (now - session.LastActivity > maxAge)
            {
                expiredSessions.Add(sessionId);
            }
        }

        foreach (var sessionId in expiredSessions)
        {
            await RemoveSessionAsync(sessionId, cancellationToken);
        }

        if (expiredSessions.Count > 0)
        {
            _logger.LogInformation("Cleaned up {Count} expired sessions", expiredSessions.Count);
        }
    }
}

/// <summary>
/// Represents a client database session.
/// Tracks connection state, authentication, and active transactions.
/// C# 15: Uses primary constructor for immutability.
/// </summary>
public sealed class ClientSession(
    string sessionId,
    DatabaseInstance databaseInstance,
    string? userName,
    string clientAddress,
    DateTimeOffset createdAt,
    DatabaseRole role = DatabaseRole.Reader,
    string tenantId = "default",
    SqlDialectKind? dialect = null,
    ClaimsPrincipal? principal = null)
{
    /// <summary>
    /// Gets the unique session identifier.
    /// </summary>
    public string SessionId { get; } = sessionId;

    /// <summary>Gets the SQL dialect profile selected for this session (database default unless overridden).</summary>
    public SqlDialectKind Dialect { get; } = dialect ?? databaseInstance.Configuration.Dialect;

    /// <summary>Pushes this session's dialect (and session key for T-SQL variables) for the current statement.</summary>
    public IDisposable PushDialect() => SharpCoreDB.Services.DialectContext.Push(Dialect, SessionId);

    /// <summary>
    /// Gets the target database instance.
    /// </summary>
    public DatabaseInstance DatabaseInstance { get; } = databaseInstance;

    /// <summary>
    /// Gets the authenticated username.
    /// </summary>
    public string? UserName { get; } = userName;

    /// <summary>
    /// Gets the owning tenant identifier.
    /// </summary>
    public string TenantId { get; } = tenantId;

    /// <summary>
    /// Gets the client network address.
    /// </summary>
    public string ClientAddress { get; } = clientAddress;

    /// <summary>
    /// Gets the session creation timestamp.
    /// </summary>
    public DateTimeOffset CreatedAt { get; } = createdAt;

    /// <summary>
    /// Gets the authenticated user's RBAC role.
    /// </summary>
    public DatabaseRole Role { get; } = role;

    /// <summary>
    /// Gets the authenticated principal whose tenant and database scope govern this session's statements.
    /// </summary>
    public ClaimsPrincipal? Principal { get; } = principal;

    /// <summary>
    /// Gets or sets the last activity timestamp.
    /// </summary>
    public DateTimeOffset LastActivity { get; set; } = createdAt;

    /// <summary>
    /// Gets or sets the active transaction ID.
    /// </summary>
    public string? ActiveTransactionId { get; set; }

    /// <summary>
    /// Gets whether the session has an active transaction.
    /// </summary>
    public bool HasActiveTransaction => !string.IsNullOrEmpty(ActiveTransactionId);

    /// <summary>
    /// Gets or sets the INSERT statements buffered for the active logical transaction (issue #613). <c>null</c> when no
    /// transaction is open or nothing is buffered.
    /// </summary>
    internal List<SharpCoreDB.Server.Core.Transactions.BufferedInsert>? PendingInserts { get; set; }

    /// <summary>
    /// Gets or sets whether the buffered writes were flushed into the database's storage transaction (this session
    /// owns the gate). Issue #613.
    /// </summary>
    internal bool StorageTransactionOpen { get; set; }

    /// <summary>
    /// Gets or sets this session's open transaction on a multi-writer database's MVCC store (requirement R-CW):
    /// <c>BEGIN</c> opens it, every statement runs inside <c>MvccContext.Use(...)</c>, and <c>COMMIT</c> /
    /// <c>ROLLBACK</c> ends it. <see langword="null"/> when no transaction is open — and always on the single-writer
    /// engine, whose transaction is the gate-owned storage transaction instead.
    /// </summary>
    internal SharpCoreDB.Storage.Mvcc.IMvccTransaction? MvccTransaction { get; set; }

    /// <summary>
    /// Gets or sets change events captured for the open transaction (epic #1230). They are published only after a
    /// successful commit and discarded on rollback or session removal.
    /// </summary>
    internal List<SharpCoreDB.Server.Core.Notifications.CapturedChange>? PendingChanges { get; set; }

    /// <summary>
    /// Gets the session duration.
    /// </summary>
    public TimeSpan Duration => DateTimeOffset.UtcNow - CreatedAt;
}
