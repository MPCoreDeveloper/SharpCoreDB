// <copyright file="DatabaseService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Protocol;
using System.Runtime.CompilerServices;
using IsolationLevel = SharpCoreDB.Server.Protocol.IsolationLevel;
using Google.Protobuf;
using System.Diagnostics;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Grpc;
using SharpCoreDB.Server.Core.Notifications;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// gRPC service implementation for SharpCoreDB.
/// Handles all database operations with streaming support.
/// C# 15: Uses primary constructor for dependency injection.
/// </summary>
public sealed class DatabaseService(
    DatabaseRegistry databaseRegistry,
    SessionManager sessionManager,
    UserAuthenticationService authService,
    TenantQuotaEnforcementService tenantQuotaEnforcementService,
    TenantSecurityAuditService securityAuditService,
    ILogger<DatabaseService> logger,
    MetricsCollector metricsCollector,
    RowLevelPolicyEngine? rowLevelPolicyEngine = null,
    CrossNodeFanOutService? crossNodeFanOut = null) : Server.Protocol.DatabaseService.DatabaseServiceBase
{
    private readonly DatabaseRegistry _databaseRegistry = databaseRegistry;
    private readonly CrossNodeFanOutService? _crossNodeFanOut = crossNodeFanOut;
    private readonly SessionManager _sessionManager = sessionManager;
    private readonly UserAuthenticationService _authService = authService;
    private readonly TenantQuotaEnforcementService _tenantQuotaEnforcementService = tenantQuotaEnforcementService;
    private readonly TenantSecurityAuditService _securityAuditService = securityAuditService;
    private readonly ILogger<DatabaseService> _logger = logger;
    private readonly MetricsCollector _metricsCollector = metricsCollector;
    private readonly RowLevelPolicyEngine? _rowLevelPolicyEngine = rowLevelPolicyEngine;

    /// <summary>
    /// How long a session waits for another transaction on the same database to release before failing (issue #564).
    /// </summary>
    private static readonly TimeSpan TransactionGateTimeout = TimeSpan.FromSeconds(10);

    private const string TransactionBusyMessage =
        "Another transaction is active on this database. Retry after it commits or rolls back.";

    private const string UnknownIdentity = "unknown";

    private static RpcException TransactionBusy() =>
        new(new Status(StatusCode.FailedPrecondition, TransactionBusyMessage));

    /// <summary>
    /// Executes a write under the database's transaction gate (issue #564). A session with an active transaction takes
    /// ownership of the single storage transaction on its first write and keeps it until commit/rollback; a
    /// non-transactional write runs alone, so it never executes inside another session's open transaction.
    /// </summary>
    /// <param name="session">The writing session.</param>
    /// <param name="connection">A pooled connection to the session's database.</param>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="parameters">Bound parameters.</param>
    /// <param name="context">The call context.</param>
    /// <returns>The engine's affected-row count.</returns>
    private async Task<int> ExecuteWriteAsync(
        ClientSession session,
        PooledConnection connection,
        string sql,
        Dictionary<string, object?> parameters,
        ServerCallContext context)
    {
        using var dialectScope = session.PushDialect();
        var gate = session.DatabaseInstance.TransactionGate;

        // Requirement R-CW: a multi-writer database writes on its MVCC store — inside the session's own transaction
        // when it has one, otherwise as an autocommit statement. No gate: the store refuses a contested row instead of
        // blocking the database (R1, R3, R4), so the buffered-INSERT coordinator is not needed either.
        if (session.DatabaseInstance.IsMultiWriter)
        {
            return await Transactions.MvccSessionTransactions.WriteAsync(session, async () =>
            {
                await connection.Database.ExecuteSQLAsync(sql, parameters, context.CancellationToken).ConfigureAwait(false);
                return connection.Database.GetLastChanges();
            }).ConfigureAwait(false);
        }

        if (session.HasActiveTransaction)
        {
            // Issue #613: buffer a single-row INSERT; it is applied at commit, or earlier only when a read cannot be
            // overlaid. Buffering is what lets two transactions hold writes without serializing.
            if (!session.StorageTransactionOpen &&
                Transactions.TransactionCoordinator.TryBufferInsert(session, connection.Database, sql, parameters))
            {
                return 1;
            }

            if (!await Transactions.TransactionCoordinator.MaterializeAsync(session, connection, context.CancellationToken).ConfigureAwait(false))
            {
                // Issue #573: record the conflict so Operate can show which session is blocked and who holds it.
                ManagementActivityRegistry.RecordTransactionConflict(
                    session.SessionId,
                    session.DatabaseInstance.Configuration.Name,
                    session.UserName,
                    FindTransactionHolder(session));

                throw TransactionBusy();
            }

            await connection.Database.ExecuteSQLAsync(sql, parameters, context.CancellationToken).ConfigureAwait(false);
            return connection.Database.GetLastChanges();
        }

        if (!await gate.EnterAsync(TransactionGateTimeout, context.CancellationToken).ConfigureAwait(false))
        {
            throw TransactionBusy();
        }

        try
        {
            await connection.Database.ExecuteSQLAsync(sql, parameters, context.CancellationToken).ConfigureAwait(false);
            return connection.Database.GetLastChanges();
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// Ends a session's transaction (issue #564): commits or rolls back the storage transaction it owns, releases the
    /// database gate, and clears the session's transaction id. A transaction that never wrote owns no storage
    /// transaction, so it only clears the id.
    /// </summary>
    /// <param name="session">The session ending its transaction.</param>
    /// <param name="context">The call context.</param>
    /// <param name="commit">Whether to commit (<c>true</c>) or roll back (<c>false</c>).</param>
    private async Task EndTransactionAsync(ClientSession session, ServerCallContext context, bool commit)
    {
        // Requirement R-CW: on a multi-writer database the session's own MVCC transaction ends — commit or rollback —
        // and its id is released. No gate, no buffered-INSERT coordinator: the store has the versions already.
        if (session.DatabaseInstance.IsMultiWriter)
        {
            var committed = Transactions.MvccSessionTransactions.End(session, commit);
            if (committed)
            {
                ChangeCapture.PublishPending(session);
            }
            else
            {
                ChangeCapture.DiscardPending(session);
            }

            session.DatabaseInstance.RowLocks.ReleaseSession(session.SessionId);
            session.PendingInserts = null;
            session.StorageTransactionOpen = false;
            session.ActiveTransactionId = null;
            return;
        }

        var gate = session.DatabaseInstance.TransactionGate;
        var changesPublished = false;

        // Issue #613: a buffered-but-not-yet-materialised transaction is flushed before commit.
        if (commit)
        {
            await MaterializeBeforeCommitAsync(session, context).ConfigureAwait(false);
        }

        if (session.StorageTransactionOpen || gate.IsOwner(session.SessionId))
        {
            await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken).ConfigureAwait(false);

            try
            {
                if (commit)
                {
                    connection.Database.CommitStorageTransaction();
                    ChangeCapture.PublishPending(session);
                    changesPublished = true;
                }
                else
                {
                    connection.Database.RollbackStorageTransaction();
                    ChangeCapture.DiscardPending(session);
                }
            }
            catch
            {
                ChangeCapture.DiscardPending(session);
                if (commit)
                {
                    try
                    {
                        connection.Database.RollbackStorageTransaction();
                    }
                    catch (Exception rollbackEx)
                    {
                        _logger.LogWarning(rollbackEx, "Rollback after a failed commit failed for session {SessionId}", session.SessionId);
                    }
                }

                gate.ReleaseOwnership(session.SessionId);
                throw;
            }

            gate.ReleaseOwnership(session.SessionId);
        }

        if (commit && !changesPublished)
        {
            ChangeCapture.PublishPending(session);
        }
        else if (!commit)
        {
            ChangeCapture.DiscardPending(session);
        }

        session.PendingInserts = null;
        session.StorageTransactionOpen = false;
        session.ActiveTransactionId = null;
    }

    /// <summary>
    /// Flushes a buffered-but-not-yet-materialised transaction before commit (issue #613). Split out of
    /// <see cref="EndTransactionAsync"/> to keep that method's cognitive complexity low.
    /// </summary>
    /// <param name="session">The session ending its transaction.</param>
    /// <param name="context">The call context.</param>
    private static async Task MaterializeBeforeCommitAsync(ClientSession session, ServerCallContext context)
    {
        if (session.StorageTransactionOpen || session.PendingInserts is not { Count: > 0 })
        {
            return;
        }

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        if (!await Transactions.TransactionCoordinator.MaterializeAsync(session, connection, context.CancellationToken).ConfigureAwait(false))
        {
            throw TransactionBusy();
        }
    }

    /// <summary>
    /// Establishes a database connection and creates a session.
    /// Authenticates user credentials and returns a JWT token with RBAC role claims.
    /// </summary>
    public override async Task<ConnectResponse> Connect(ConnectRequest request, ServerCallContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = context.Method;
        var requestedUser = request.UserName ?? "anonymous";
        var databaseName = string.IsNullOrWhiteSpace(request.DatabaseName)
            ? "master"
            : request.DatabaseName;

        try
        {
            _logger.LogInformation("Connect request from client '{Client}' for database '{Database}'",
                request.ClientName, databaseName);

            // Validate database exists
            if (!_databaseRegistry.DatabaseExists(databaseName))
            {
                EmitConnectEvent(
                    requestedUser,
                    tenantId: UnknownIdentity,
                    databaseName,
                    isAllowed: false,
                    code: "CONNECT_DATABASE_NOT_FOUND",
                    reason: "Database does not exist");

                _metricsCollector.RecordFailedRequest(method, "DATABASE_NOT_FOUND");
                return new ConnectResponse
                {
                    Status = ConnectionStatus.DatabaseNotFound
                };
            }

            // Authenticate user credentials
            var sessionId = Guid.NewGuid().ToString();

            if (string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrWhiteSpace(request.Password))
            {
                // A missing credential is a rejected login, not a server failure. Authenticate throws on empty
                // input, and the catch-all below turned that into ServerUnavailable — an error the caller could
                // not act on (a client whose connection string carries no password hit exactly this).
                _logger.LogWarning(
                    "Connect rejected: no username or password supplied for database '{Database}'",
                    databaseName);

                EmitConnectEvent(
                    requestedUser,
                    tenantId: UnknownIdentity,
                    databaseName,
                    isAllowed: false,
                    code: "CONNECT_MISSING_CREDENTIALS",
                    reason: "Username or password missing");

                _metricsCollector.RecordFailedRequest(method, "MISSING_CREDENTIALS");
                return new ConnectResponse
                {
                    Status = ConnectionStatus.InvalidCredentials
                };
            }

            var authResult = _authService.Authenticate(
                request.UserName ?? string.Empty,
                request.Password ?? string.Empty,
                sessionId);

            if (!authResult.IsAuthenticated)
            {
                _logger.LogWarning("Connect failed: invalid credentials for user '{User}'", request.UserName);
                EmitConnectEvent(
                    requestedUser,
                    tenantId: UnknownIdentity,
                    databaseName,
                    isAllowed: false,
                    code: "CONNECT_INVALID_CREDENTIALS",
                    reason: "Authentication failed");

                _metricsCollector.RecordFailedRequest(method, "INVALID_CREDENTIALS");
                return new ConnectResponse
                {
                    Status = ConnectionStatus.InvalidCredentials
                };
            }

            var tenantId = _authService.GetUserTenantId(request.UserName ?? string.Empty) ?? "default";
            SqlDialectKind? requestedDialect;
            try
            {
                requestedDialect = SessionDialectSelection.FromProperties(request.ConnectionProperties);
            }
            catch (ArgumentException ex)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
            }

            // Create session with authenticated role
            var session = await _sessionManager.CreateSessionAsync(
                databaseName,
                request.UserName,
                context.Peer,
                authResult.Role,
                tenantId,
                principal: null,
                cancellationToken: context.CancellationToken,
                sessionId: sessionId,
                dialect: requestedDialect).ConfigureAwait(false);

            EmitConnectEvent(
                requestedUser,
                tenantId,
                databaseName,
                isAllowed: true,
                code: "CONNECT_OK",
                reason: "Connect succeeded");

            _metricsCollector.IncrementActiveSessions();
            var elapsed = Stopwatch.GetElapsedTime(start);
            _metricsCollector.RecordSuccessfulRequest(method, elapsed.TotalMilliseconds, 128, 192, 0);

            return new ConnectResponse
            {
                SessionId = session.SessionId,
                // The version the client is told it connected to. Derived (ProductVersion), not written out:
                // this said "1.5.0" on the 2.3.1 build, so every client that displays it — SCDMS included —
                // showed the wrong release.
                ServerVersion = ProductVersion.Current,
                // Connect is the login: the credential check above already minted the JWT (bound to this
                // session id), and the client needs it for every following RPC. It used to be discarded, so a
                // client that authenticated correctly was still rejected on its next call (issue #550).
                AccessToken = authResult.Token ?? string.Empty,
                SupportedFeatures = { GrpcCapabilityContract.SupportedFeatures },
                Status = ConnectionStatus.Success
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Connect denied by database grants for user '{User}'", request.UserName);
            EmitConnectEvent(
                requestedUser,
                tenantId: _authService.GetUserTenantId(request.UserName ?? string.Empty) ?? "default",
                databaseName,
                isAllowed: false,
                code: "CONNECT_DATABASE_GRANT_DENIED",
                reason: ex.Message);

            _metricsCollector.RecordFailedRequest(method, "DATABASE_GRANT_DENIED");
            return new ConnectResponse
            {
                Status = ConnectionStatus.InvalidCredentials
            };
        }
        catch (TenantQuotaExceededException ex)
        {
            _logger.LogWarning(ex, "Connect throttled by tenant quota");
            EmitConnectEvent(
                requestedUser,
                tenantId: _authService.GetUserTenantId(request.UserName ?? string.Empty) ?? "default",
                databaseName,
                isAllowed: false,
                code: ex.Code,
                reason: ex.Message);

            _metricsCollector.RecordFailedRequest(method, ex.Code);
            return new ConnectResponse
            {
                Status = ConnectionStatus.ConnectionLimitExceeded
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Connect request failed");
            EmitConnectEvent(
                requestedUser,
                tenantId: _authService.GetUserTenantId(request.UserName ?? string.Empty) ?? UnknownIdentity,
                databaseName,
                isAllowed: false,
                code: "CONNECT_SERVER_UNAVAILABLE",
                reason: ex.Message);

            _metricsCollector.RecordFailedRequest(method, "SERVER_UNAVAILABLE");
            return new ConnectResponse
            {
                Status = ConnectionStatus.ServerUnavailable
            };
        }
    }

    /// <summary>
    /// Disconnects a client session.
    /// </summary>
    public override async Task<DisconnectResponse> Disconnect(DisconnectRequest request, ServerCallContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = context.Method;

        try
        {
            // Issue #563: the transaction rollback now lives in SessionManager.RemoveSessionAsync, so every
            // removal path (disconnect, expiry, quota cleanup, REST) behaves identically and this handler is a
            // thin caller. Issue #560's guarantee — an open transaction never leaks past its session — holds.
            await _sessionManager.RemoveSessionAsync(request.SessionId, context.CancellationToken);
            _metricsCollector.DecrementActiveSessions();
            var elapsed = Stopwatch.GetElapsedTime(start);
            _metricsCollector.RecordSuccessfulRequest(method, elapsed.TotalMilliseconds, 64, 64, 0);
            return new DisconnectResponse { Success = true };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Disconnect request failed for session {SessionId}", request.SessionId);
            _metricsCollector.RecordFailedRequest(method, "DISCONNECT_FAILED");
            return new DisconnectResponse { Success = false };
        }
    }

    /// <summary>
    /// Health check ping.
    /// </summary>
    public override Task<PingResponse> Ping(PingRequest request, ServerCallContext context)
    {
        return Task.FromResult(new PingResponse
        {
            ServerTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ActiveConnections = _sessionManager.ActiveSessionCount
        });
    }

    /// <summary>
    /// Executes a SQL query with streaming results.
    /// PRIMARY USE CASE - optimized for performance with metrics tracking.
    /// </summary>
    public override async Task ExecuteQuery(QueryRequest request, IServerStreamWriter<QueryResponse> responseStream, ServerCallContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = context.Method;

        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken).ConfigureAwait(false);
        if (session == null)
        {
            _metricsCollector.RecordFailedRequest(method, "UNAUTHENTICATED");
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        await _tenantQuotaEnforcementService
            .EnsureRequestQuotaAsync(session.TenantId, method, cancellationToken: context.CancellationToken)
            .ConfigureAwait(false);

        using var dialectScope = session.PushDialect();
        await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken).ConfigureAwait(false);

        var totalBytesReceived = 128 + (request.Sql?.Length ?? 0);
        var totalBytesSent = 0L;
        var totalRowsReturned = 0;

        if (string.IsNullOrWhiteSpace(request.Sql))
        {
            _metricsCollector.RecordFailedRequest(method, "INVALID_ARGUMENT");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "SQL is required."));
        }

        // Hardening: refuse an oversized statement before it is parsed and compiled. gRPC's message limit is a
        // transport guard; a 20 MB statement that passes it still costs the engine a full parse and plan.
        if (!RequestLimits.IsStatementLengthAllowed(request.Sql))
        {
            _metricsCollector.RecordFailedRequest(method, RequestLimits.StatementTooLongCode);
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                $"SQL exceeds the {RequestLimits.MaxStatementLength} character limit."));
        }

        var sql = request.Sql;

        // Issue #564: while another session owns the database's storage transaction, any read — a plain
        // (non-transactional) reader included — would see that session's uncommitted rows. Wait (bounded) for the
        // owner to commit or roll back. The owner reads its own writes directly.
        // Issue #613: for a transaction with buffered INSERTs, decide overlay vs materialise BEFORE taking the gate.
        // Overlay reads committed state (entering the gate as a non-owner) and appends the buffered rows; anything the
        // overlay cannot reproduce is materialised first, so the engine sees every write. Doing this before the gate
        // avoids a self-deadlock (materialising takes ownership of the very gate a non-owner read would hold).
        var overlayEligible = false;
        string? overlayTable = null;
        string? overlayWhere = null;
        IReadOnlyList<string>? overlayColumns = null;
        if (session.HasActiveTransaction && !session.StorageTransactionOpen &&
            session.PendingInserts is { Count: > 0 } &&
            !SqliteMasterQuery.IsSqliteMaster(sql))
        {
            if (Transactions.StatementInspector.TryParseSimpleSelect(sql, out var ovTable, out var ovWhere, out var ovColumns)
                && Transactions.TransactionCoordinator.HasPendingInsertsFor(session, ovTable))
            {
                overlayEligible = true;
                overlayTable = ovTable;
                overlayWhere = ovWhere;
                overlayColumns = ovColumns;
            }
            else if (!await Transactions.TransactionCoordinator.MaterializeAsync(session, connection, context.CancellationToken).ConfigureAwait(false))
            {
                throw TransactionBusy();
            }
        }

        var transactionGate = session.DatabaseInstance.TransactionGate;
        var gateEntered = false;
        IDisposable? mvccContextScope = null;
        SharpCoreDB.Storage.Mvcc.IMvccSnapshot? mvccSnapshot = null;
        if (session.DatabaseInstance.IsMultiWriter)
        {
            // Requirement R-CW: a read runs inside the session's own transaction when it has one (read-your-writes),
            // otherwise at a pinned snapshot of the committed state — it never waits for another session's open
            // writer (R2) and never enters the single-writer gate.
            if (session.MvccTransaction is { } mvccTransaction)
            {
                mvccContextScope = SharpCoreDB.Storage.Mvcc.MvccContext.Use(mvccTransaction);
            }
            else
            {
                mvccSnapshot = session.DatabaseInstance.MvccStore!.AcquireSnapshot();
                mvccContextScope = SharpCoreDB.Storage.Mvcc.MvccContext.Use(mvccSnapshot);
            }
        }
        else if (!transactionGate.IsOwner(session.SessionId))
        {
            if (!await transactionGate.EnterAsync(TransactionGateTimeout, context.CancellationToken).ConfigureAwait(false))
            {
                throw TransactionBusy();
            }

            gateEntered = true;
        }

        try
        {
            var executionStart = Stopwatch.GetTimestamp();
            var parameters = ToParameterDictionary(request.Parameters);

            List<Dictionary<string, object>> result;
            IReadOnlyList<string> columnNames;
            string? projectionTable;

            if (SqliteMasterQuery.IsSqliteMaster(sql))
            {
                // Issue #558: answer sqlite_master / sqlite_schema from the engine metadata — honouring the SELECT
                // projection, the WHERE filter and ORDER BY — with index rows and a real CREATE DDL, instead of the
                // engine parser's five fixed, projection-ignoring columns.
                var catalog = SqliteMasterQuery.Execute(connection.Database, sql);
                result = catalog.Rows;
                columnNames = catalog.Columns;
                projectionTable = null;
            }
            else
            {
                // Issue #556: bound the (synchronous) engine call with the request timeout and the call
                // cancellation token, so a client that cancels / times out gets a prompt status instead of pinning
                // a worker until the query finishes.
                // Issue #573: advertise the statement while it runs, so Operate can show active queries.
                using var activity = ManagementActivityRegistry.Begin(
                    session.SessionId,
                    session.DatabaseInstance.Configuration.Name,
                    session.UserName,
                    sql);

                result = await ExecuteWithTimeoutAsync(
                    () => connection.Database.ExecuteQuery(sql, parameters),
                    request.TimeoutMs,
                    context.CancellationToken).ConfigureAwait(false);

                // Issue #613: read-your-writes — append the buffered INSERTs that this simple SELECT must see.
                if (overlayEligible && overlayTable is not null)
                {
                    result.AddRange(Transactions.TransactionCoordinator.BuildOverlay(
                        connection.Database,
                        session,
                        overlayTable,
                        overlayWhere,
                        overlayColumns));
                }

                // Row-level policy: filter results by tenant discriminator
                if (_rowLevelPolicyEngine is not null && result.Count > 0)
                {
                    var queryTable = ExtractSelectTable(sql);
                    if (queryTable is not null)
                    {
                        var rowsBeforePolicy = result.Count;
                        result = _rowLevelPolicyEngine.FilterRows(
                            session.DatabaseInstance.Configuration.Name,
                            queryTable,
                            session.TenantId,
                            result);

                        // Issue #576: a policy that hid rows is a security event (the "RLS policy hits" stream).
                        if (result.Count < rowsBeforePolicy)
                        {
                            EmitRowPolicyEvent(
                                session,
                                isAllowed: true,
                                code: "ROW_POLICY_FILTERED",
                                reason: $"{rowsBeforePolicy - result.Count} of {rowsBeforePolicy} rows hidden by the row-level policy on '{queryTable}'.");
                        }
                    }
                }

                // Issue #554 + #556: when the result is empty, read the projection from the SQL (expanding
                // SELECT * from the schema) instead of emitting a column-less metadata frame; and report real
                // column types instead of "every column is String".
                var projection = SqlProjection.Parse(sql, connection.Database);
                projectionTable = projection.Table;
                columnNames = result.Count > 0
                    ? result[0].Keys.ToArray()
                    : projection.Names;
            }

            var fetchSize = request.Options?.FetchSize > 0 ? request.Options.FetchSize : 1000;

            // Send metadata frame first (streaming-friendly for large results)
            var metadataFrame = new QueryResponse
            {
                RowsAffected = result.Count,
                ExecutionTimeMs = 0,
                HasMore = result.Count > 0,
            };

            foreach (var columnName in columnNames)
            {
                metadataFrame.Columns.Add(new ColumnMetadata
                {
                    Name = columnName,
                    Type = SchemaCatalog.ToProtocolType(
                        SqlProjection.InferDataType(connection.Database, projectionTable, columnName, result)),
                    Nullable = true,
                });
            }

            totalBytesSent += 256;
            await responseStream.WriteAsync(metadataFrame, context.CancellationToken).ConfigureAwait(false);

            if (result.Count == 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(start);
                _metricsCollector.RecordSuccessfulRequest(method, elapsed.TotalMilliseconds, totalBytesReceived, totalBytesSent, 0);
                return;
            }

            var offset = 0;
            while (offset < result.Count)
            {
                var batchCount = Math.Min(fetchSize, result.Count - offset);
                var batchFrame = new QueryResponse
                {
                    RowsAffected = result.Count,
                    ExecutionTimeMs = 0,
                    HasMore = offset + batchCount < result.Count,
                };

                for (var i = offset; i < offset + batchCount; i++)
                {
                    var sourceRow = result[i];
                    var rowData = new RowData();

                    foreach (var columnName in columnNames)
                    {
                        sourceRow.TryGetValue(columnName, out var value);
                        rowData.Values.Add(MapParameterValue(value));
                    }

                    batchFrame.Rows.Add(rowData);
                    totalRowsReturned++;
                }

                totalBytesSent += (long)(batchCount * 128);
                await responseStream.WriteAsync(batchFrame, context.CancellationToken).ConfigureAwait(false);
                offset += batchCount;
            }

            // Final completion frame with execution metrics
            var completionFrame = new QueryResponse
            {
                RowsAffected = result.Count,
                ExecutionTimeMs = Stopwatch.GetElapsedTime(executionStart).TotalMilliseconds,
                HasMore = false,
            };

            totalBytesSent += 256;
            await responseStream.WriteAsync(completionFrame, context.CancellationToken).ConfigureAwait(false);

            var totalElapsed = Stopwatch.GetElapsedTime(start);
            _metricsCollector.RecordSuccessfulRequest(method, totalElapsed.TotalMilliseconds, totalBytesReceived, totalBytesSent, totalRowsReturned);
        }
        catch (TenantQuotaExceededException ex)
        {
            _metricsCollector.RecordFailedRequest(method, ex.Code);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Query execution failed for session {SessionId}", request.SessionId);
            _metricsCollector.RecordFailedRequest(method, "INVALID_OPERATION");
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
        finally
        {
            mvccContextScope?.Dispose();
            mvccSnapshot?.Dispose();

            if (gateEntered)
            {
                transactionGate.Exit();
            }
        }
    }

    private MetricsCollector GetMetricsCollector()
    {
        return _databaseRegistry.GetType().Assembly
            .GetTypes()
            .FirstOrDefault(t => t.Name == "MetricsCollector") != null
            ? (MetricsCollector?)null ?? throw new InvalidOperationException("MetricsCollector not available")
            : throw new InvalidOperationException("MetricsCollector not available");
    }

    /// <summary>
    /// Executes a non-query SQL statement (INSERT/UPDATE/DELETE).
    /// </summary>
    public override async Task<NonQueryResponse> ExecuteNonQuery(NonQueryRequest request, ServerCallContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = context.Method;

        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken);
        if (session == null)
        {
            _metricsCollector.RecordFailedRequest(method, "UNAUTHENTICATED");
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        await _tenantQuotaEnforcementService
            .EnsureRequestQuotaAsync(session.TenantId, context.Method, cancellationToken: context.CancellationToken)
            .ConfigureAwait(false);

        await _tenantQuotaEnforcementService
            .EnsureStorageQuotaAsync(
                session.TenantId,
                session.DatabaseInstance.Configuration.DatabasePath,
                context.Method,
                context.CancellationToken)
            .ConfigureAwait(false);

        // Hardening (bug fix): an empty statement used to reach the engine and surface as Internal, and an
        // oversized one as a long parse. Both are client errors and answer InvalidArgument.
        if (string.IsNullOrWhiteSpace(request.Sql))
        {
            _metricsCollector.RecordFailedRequest(method, "INVALID_ARGUMENT");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "SQL is required."));
        }

        if (!RequestLimits.IsStatementLengthAllowed(request.Sql))
        {
            _metricsCollector.RecordFailedRequest(method, RequestLimits.StatementTooLongCode);
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                $"SQL exceeds the {RequestLimits.MaxStatementLength} character limit."));
        }

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken);

        try
        {
            var executionStart = Stopwatch.GetTimestamp();

            var sql = request.Sql;
            var parameters = ToParameterDictionary(request.Parameters);

            // Issue #573: a write is work the server is executing too, so it belongs in the activity snapshot.
            using var activity = ManagementActivityRegistry.Begin(
                session.SessionId,
                session.DatabaseInstance.Configuration.Name,
                session.UserName,
                sql);

            // Row-level policy: validate writes against tenant discriminator
            if (_rowLevelPolicyEngine is not null)
            {
                var writeDecision = _rowLevelPolicyEngine.ValidateWriteStatement(
                    session.DatabaseInstance.Configuration.Name,
                    sql,
                    session.TenantId);

                if (!writeDecision.IsAllowed)
                {
                    _metricsCollector.RecordFailedRequest(method, "ROW_POLICY_DENIED");

                    // Issue #576: a denied write is a security event for the audit stream.
                    EmitRowPolicyEvent(
                        session,
                        isAllowed: false,
                        code: "ROW_POLICY_WRITE_DENIED",
                        reason: writeDecision.DenialReason ?? "Row-level policy denied the write.");

                    throw new RpcException(new Status(StatusCode.PermissionDenied, writeDecision.DenialReason ?? "Row-level policy denied the write."));
                }
            }

            var capture = ChangeCapture.Prepare(session, connection.Database, sql, parameters);
            var rowsAffected = await ExecuteWriteAsync(session, connection, sql, parameters, context).ConfigureAwait(false);
            ChangeCapture.Record(session, capture, connection.Database, rowsAffected);

            var executionTime = Stopwatch.GetElapsedTime(executionStart);
            var elapsed = Stopwatch.GetElapsedTime(start);
            _metricsCollector.RecordSuccessfulRequest(method, elapsed.TotalMilliseconds, request.Sql?.Length ?? 0, 96, rowsAffected);

            return new NonQueryResponse
            {
                RowsAffected = rowsAffected,
                ExecutionTimeMs = executionTime.TotalMilliseconds
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (SharpCoreDB.Storage.Mvcc.MvccWriteConflictException ex)
        {
            // Requirement R-CW (R4): the row is owned by another open transaction. Retryable — gRPC's Aborted, the
            // status a client retries (PostgreSQL answers the same situation with SQLSTATE 40001, serialization_failure).
            _metricsCollector.RecordFailedRequest(method, "SERIALIZATION_FAILURE");
            throw new RpcException(new Status(StatusCode.Aborted, ex.Message));
        }
        catch (TenantQuotaExceededException ex)
        {
            _metricsCollector.RecordFailedRequest(method, ex.Code);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Non-query execution failed for session {SessionId}", request.SessionId);
            _metricsCollector.RecordFailedRequest(method, "NONQUERY_FAILED");
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
    }

    /// <summary>
    /// Reads the schema of the session's database — tables, columns, and optionally constraints and indexes.
    /// <para>
    /// Issue #546: the RPC was declared in <c>sharpcoredb.proto</c> but never implemented, so a gRPC client could
    /// not discover primary keys, unique constraints or row identity at all while the embedded contract had them.
    /// The response is built by <see cref="SchemaCatalog"/>, the same reader the REST <c>/schema</c> endpoint uses.
    /// </para>
    /// <para>
    /// A column's ordinal is its zero-based position in <c>TableSchema.Columns</c>. A <c>database_name</c> that
    /// differs from the session's database is refused rather than silently served: a session is bound to one
    /// database, and cross-database metadata would bypass the grant checked at connect time.
    /// </para>
    /// </summary>
    public override async Task<SchemaResponse> GetSchema(SchemaRequest request, ServerCallContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = context.Method;

        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken).ConfigureAwait(false);
        if (session == null)
        {
            _metricsCollector.RecordFailedRequest(method, "UNAUTHENTICATED");
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        var sessionDatabase = session.DatabaseInstance.Configuration.Name;
        if (!string.IsNullOrWhiteSpace(request.DatabaseName) &&
            !string.Equals(request.DatabaseName.Trim(), sessionDatabase, StringComparison.OrdinalIgnoreCase))
        {
            _metricsCollector.RecordFailedRequest(method, "DATABASE_MISMATCH");
            throw new RpcException(new Status(
                StatusCode.PermissionDenied,
                $"Session '{request.SessionId}' is bound to database '{sessionDatabase}'; a schema request for " +
                $"'{request.DatabaseName}' is not allowed. Connect to that database instead."));
        }

        await _tenantQuotaEnforcementService
            .EnsureRequestQuotaAsync(session.TenantId, method, cancellationToken: context.CancellationToken)
            .ConfigureAwait(false);

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken).ConfigureAwait(false);

        try
        {
            var response = SchemaCatalog.BuildSchemaResponse(
                connection.Database,
                string.IsNullOrWhiteSpace(request.TableName) ? null : request.TableName.Trim(),
                request.IncludeIndexes,
                request.IncludeConstraints,
                request.IncludeCreateTableScript,
                request.IncludeProcedures,
                request.IncludeSequences);

            var elapsed = Stopwatch.GetElapsedTime(start);
            _metricsCollector.RecordSuccessfulRequest(
                method,
                elapsed.TotalMilliseconds,
                request.CalculateSize(),
                response.CalculateSize(),
                response.Tables.Count);

            return response;
        }
        catch (TenantQuotaExceededException ex)
        {
            _metricsCollector.RecordFailedRequest(method, ex.Code);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Schema retrieval failed for session {SessionId}", request.SessionId);
            _metricsCollector.RecordFailedRequest(method, "SCHEMA_FAILED");
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
    }

    /// <summary>
    /// Begins a database transaction.
    /// </summary>
    public override async Task<BeginTxResponse> BeginTransaction(BeginTxRequest request, ServerCallContext context)
    {
        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken);
        if (session == null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        if (session.HasActiveTransaction)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "A transaction is already active on this session."));
        }

        // Issue #564: a transaction is logical when it begins — no storage transaction is opened here, so two
        // sessions can begin at the same time. The first write takes ownership of the database's single storage
        // transaction (see ExecuteNonQuery); commit and rollback release it, and session removal releases it too.
        var transactionId = Guid.NewGuid().ToString();
        session.ActiveTransactionId = transactionId;
        session.PendingInserts = null;
        session.StorageTransactionOpen = false;

        if (session.DatabaseInstance.IsMultiWriter)
        {
            // Requirement R-CW: the transaction is the session's own handle on the MVCC store from the start — its
            // snapshot is the committed watermark of this moment, and two sessions may begin at once.
            Transactions.MvccSessionTransactions.Begin(session);
        }

        _logger.LogDebug("Transaction {TransactionId} begun for session {SessionId}", transactionId, session.SessionId);

        return new BeginTxResponse
        {
            TransactionId = transactionId,
            StartTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
        };
    }

    /// <summary>
    /// Commits a database transaction.
    /// </summary>
    public override async Task<CommitTxResponse> CommitTransaction(CommitTxRequest request, ServerCallContext context)
    {
        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken);
        if (session == null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        if (!session.HasActiveTransaction)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No active transaction on this session."));
        }

        if (!string.IsNullOrEmpty(request.TransactionId) &&
            !string.Equals(request.TransactionId, session.ActiveTransactionId, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Transaction id does not match the session's active transaction."));
        }

        try
        {
            // Issue #564: only a transaction that took ownership of the storage transaction (by writing) has
            // anything to commit. A read-only transaction simply releases its id.
            await EndTransactionAsync(session, context, commit: true).ConfigureAwait(false);

            return new CommitTxResponse { Success = true };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Commit transaction failed for session {SessionId}", request.SessionId);
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
    }

    /// <summary>
    /// Rolls back a database transaction.
    /// </summary>
    public override async Task<RollbackTxResponse> RollbackTransaction(RollbackTxRequest request, ServerCallContext context)
    {
        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken);
        if (session == null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        if (!session.HasActiveTransaction)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "No active transaction on this session."));
        }

        if (!string.IsNullOrEmpty(request.TransactionId) &&
            !string.Equals(request.TransactionId, session.ActiveTransactionId, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Transaction id does not match the session's active transaction."));
        }

        try
        {
            // Issue #564: a transaction that never wrote has no storage transaction to roll back — discard its id.
            // A transaction that did write rolls the engine's storage transaction back and releases the gate.
            await EndTransactionAsync(session, context, commit: false).ConfigureAwait(false);

            return new RollbackTxResponse { Success = true };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rollback transaction failed for session {SessionId}", request.SessionId);
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
    }

    /// <summary>
    /// Executes vector search with streaming results.
    /// </summary>
    public override async Task VectorSearch(VectorSearchRequest request, IServerStreamWriter<VectorSearchResponse> responseStream, ServerCallContext context)
    {
        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken);
        if (session == null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        await using var connection = await session.DatabaseInstance.GetConnectionAsync(context.CancellationToken);

        try
        {
            _ = connection; // Placeholder until vector API wiring is finalized.

            var response = new VectorSearchResponse
            {
                SearchTimeMs = 0,
                VectorsSearched = 0,
            };

            await responseStream.WriteAsync(response, context.CancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Vector search failed for session {SessionId}", request.SessionId);
            throw new RpcException(new Status(StatusCode.Internal, ex.Message));
        }
    }

    /// <summary>
    /// Health check for monitoring systems.
    /// </summary>
    public override Task<HealthCheckResponse> HealthCheck(HealthCheckRequest request, ServerCallContext context)
    {
        return Task.FromResult(new HealthCheckResponse
        {
            Status = SharpCoreDB.Server.Protocol.HealthStatus.Healthy,
            Message = $"SharpCoreDB server is healthy - {_sessionManager.ActiveSessionCount} active connections, {_databaseRegistry.DatabaseNames.Count} databases"
        });
    }

    /// <summary>
    /// The feature set advertised by <c>Connect</c> and <c>GetServerInfo</c>. Kept in one place so the two surfaces
    /// cannot drift (issue #555: <c>ServerInfoResponse.supported_features</c> was declared but unreachable).
    /// </summary>
    /// <summary>
    /// The features this build delivers over gRPC, read from the capability contract (issue #575). It used to be a
    /// hardcoded list that advertised <c>Analytics</c> and <c>Graph</c> while <c>ExecuteAnalytics</c>,
    /// <c>GraphTraverse</c> and <c>GraphShortestPath</c> answered <c>UNIMPLEMENTED</c>.
    /// </summary>
    private static IReadOnlyList<string> AdvertisedFeatures => GrpcCapabilityContract.SupportedFeatures;

    /// <summary>
    /// Returns server information and the supported feature surface (issue #555: the RPC was declared in the proto
    /// but answered <c>UNIMPLEMENTED</c>, so a client could not read <c>supported_features</c> or server statistics).
    /// </summary>
    public override Task<ServerInfoResponse> GetServerInfo(ServerInfoRequest request, ServerCallContext context)
    {
        var snapshot = _metricsCollector.GetSnapshot();

        DateTime startTime;
        try
        {
            startTime = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        }
        catch
        {
            startTime = DateTime.UtcNow;
        }

        var response = new ServerInfoResponse
        {
            ServerVersion = ProductVersion.Current,
            ServerName = "SharpCoreDB Server",
            StartupTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                DateTime.SpecifyKind(startTime, DateTimeKind.Utc)),
            ActiveConnections = _sessionManager.ActiveSessionCount,
        };

        response.SupportedFeatures.AddRange(AdvertisedFeatures);
        foreach (var name in _databaseRegistry.DatabaseNames)
        {
            response.Databases.Add(new SharpCoreDB.Server.Protocol.DatabaseInfo { Name = name });
        }

        response.Stats = new ServerStats
        {
            TotalQueries = snapshot.QueryRequests,
            TotalConnections = snapshot.ActiveConnections,
            UptimeSeconds = Math.Max(0d, (DateTime.UtcNow - startTime).TotalSeconds),
            AverageQueryTimeMs = snapshot.AverageLatencyMs,
            TotalBytesSent = snapshot.TotalBytesSent,
            TotalBytesReceived = snapshot.TotalBytesReceived,
        };

        return Task.FromResult(response);
    }

    /// <summary>
    /// Returns a point-in-time metrics snapshot (issue #555). Each metric is a single <c>MetricPoint</c> carrying the
    /// current value, which is what a monitoring client charts.
    /// </summary>
    public override Task<MetricsResponse> GetMetrics(MetricsRequest request, ServerCallContext context)
    {
        var snapshot = _metricsCollector.GetSnapshot();
        var timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(snapshot.Timestamp);

        var response = new MetricsResponse();
        response.Metrics.Add(BuildMetric("sharpcoredb.requests.total", MetricType.Counter, snapshot.TotalRequests, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.requests.failed", MetricType.Counter, snapshot.FailedRequests, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.request.latency_ms", MetricType.Gauge, snapshot.AverageLatencyMs, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.connections.active", MetricType.Gauge, snapshot.ActiveConnections, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.sessions.active", MetricType.Gauge, snapshot.ActiveSessions, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.network.bytes_sent", MetricType.Counter, snapshot.TotalBytesSent, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.network.bytes_received", MetricType.Counter, snapshot.TotalBytesReceived, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.query.rows_returned", MetricType.Counter, snapshot.TotalRowsReturned, timestamp));

        long activeSubscriptions = 0, publishedEvents = 0, deliveredEvents = 0, droppedEvents = 0, resyncEvents = 0;
        foreach (var databaseName in _databaseRegistry.DatabaseNames)
        {
            var database = _databaseRegistry.GetDatabase(databaseName);
            if (database is null)
            {
                continue;
            }

            var metrics = database.Changes.GetMetrics();
            activeSubscriptions += metrics.ActiveSubscriptions;
            publishedEvents += metrics.Published;
            deliveredEvents += metrics.Delivered;
            droppedEvents += metrics.Dropped;
            resyncEvents += metrics.ResyncRequired;
        }

        response.Metrics.Add(BuildMetric("sharpcoredb.notifications.subscriptions.active", MetricType.Gauge, activeSubscriptions, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.notifications.events.published", MetricType.Counter, publishedEvents, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.notifications.events.delivered", MetricType.Counter, deliveredEvents, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.notifications.events.dropped", MetricType.Counter, droppedEvents, timestamp));
        response.Metrics.Add(BuildMetric("sharpcoredb.notifications.resync_required", MetricType.Counter, resyncEvents, timestamp));

        if (_crossNodeFanOut is { } crossNode)
        {
            var crossMetrics = crossNode.GetMetrics();
            response.Metrics.Add(BuildMetric("sharpcoredb.notifications.cross_node.connected_streams", MetricType.Gauge, crossMetrics.ConnectedStreams, timestamp));
            response.Metrics.Add(BuildMetric("sharpcoredb.notifications.cross_node.events_received", MetricType.Counter, crossMetrics.EventsReceived, timestamp));
            response.Metrics.Add(BuildMetric("sharpcoredb.notifications.cross_node.events_duplicates", MetricType.Counter, crossMetrics.EventsDuplicates, timestamp));
            response.Metrics.Add(BuildMetric("sharpcoredb.notifications.cross_node.max_resume_lag", MetricType.Gauge, crossMetrics.MaxResumeLag, timestamp));
            response.Metrics.Add(BuildMetric("sharpcoredb.notifications.cross_node.stream_errors", MetricType.Counter, crossMetrics.StreamErrors, timestamp));
        }

        return Task.FromResult(response);
    }

    /// <summary>
    /// Returns the live activity snapshot — the queries running right now and the recent transaction conflicts — for the
    /// Operate view (issue #573). Administrator only: the payload names sessions, users and a SQL preview, so it mirrors
    /// the administrator-only <c>GET /api/v1/management/activity</c> endpoint.
    /// </summary>
    public override Task<GetActivityResponse> GetActivity(GetActivityRequest request, ServerCallContext context)
    {
        var snapshot = ManagementActivityRegistry.Snapshot(_sessionManager.ActiveSessionCount);
        var response = new GetActivityResponse
        {
            Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(snapshot.Timestamp),
            ActiveSessionCount = snapshot.ActiveSessionCount,
        };

        foreach (var query in snapshot.ActiveQueries)
        {
            response.ActiveQueries.Add(new ActivityQuery
            {
                SessionId = query.SessionId,
                Database = query.Database,
                User = query.User,
                SqlPreview = query.SqlPreview,
                Started = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(query.StartedUtc),
                ElapsedMs = query.ElapsedMs,
            });
        }

        foreach (var conflict in snapshot.TransactionConflicts)
        {
            response.TransactionConflicts.Add(new ActivityConflict
            {
                SessionId = conflict.SessionId,
                Database = conflict.Database,
                User = conflict.User,
                BlockedBySession = conflict.BlockedBySession,
                At = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(conflict.AtUtc),
            });
        }

        return Task.FromResult(response);
    }

    /// <summary>
    /// Returns the versioned, JSON-serializable query plan for a SELECT (issue #569) — the same model the embedded
    /// <c>EXPLAIN</c> returns, so a plan explorer gets byte-identical JSON over the engine and gRPC.
    /// </summary>
    public override Task<ExplainResponse> Explain(ExplainRequest request, ServerCallContext context)
    {
        var plan = SharpCoreDB.Services.QueryPlanExplainer.Explain(request?.Sql ?? string.Empty);
        return Task.FromResult(new ExplainResponse
        {
            Version = plan.Version,
            Format = "json",
            PlanJson = plan.ToJson(),
        });
    }

    /// <summary>
    /// Returns the recent security audit events — row-level policy evaluations, failed connections, grant/provisioning
    /// events — for the Security view (issue #576). Administrator only: the payload names principals and databases.
    /// </summary>
    public override Task<GetSecurityAuditResponse> GetSecurityAudit(GetSecurityAuditRequest request, ServerCallContext context)
    {
        var maxCount = request is { MaxCount: > 0 } ? request.MaxCount : 100;
        var events = _securityAuditService.GetRecent(maxCount);

        var response = new GetSecurityAuditResponse { TotalRetained = _securityAuditService.RetainedCount };
        foreach (var auditEvent in events)
        {
            response.Events.Add(new SecurityAuditEvent
            {
                Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                    DateTime.SpecifyKind(auditEvent.TimestampUtc, DateTimeKind.Utc)),
                EventType = auditEvent.EventType.ToString(),
                TenantId = auditEvent.TenantId,
                Database = auditEvent.DatabaseName,
                Principal = auditEvent.Principal,
                Protocol = auditEvent.Protocol,
                IsAllowed = auditEvent.IsAllowed,
                DecisionCode = auditEvent.DecisionCode,
                Reason = auditEvent.Reason,
            });
        }

        return Task.FromResult(response);
    }

    /// <summary>
    /// Takes a backup of a hosted database over gRPC (issues #572, #612), mirroring
    /// <c>POST /api/v1/backup/start</c>. <c>kind</c> selects full (default), differential or incremental, and
    /// <c>base_id</c> names the backup a delta is measured against. Administrator only.
    /// </summary>
    public override async Task<StartBackupResponse> StartBackup(StartBackupRequest request, ServerCallContext context)
    {
        var service = new SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService(_databaseRegistry);
        var kind = string.IsNullOrWhiteSpace(request.Kind)
            ? SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService.FullKind
            : request.Kind.Trim();
        var baseId = string.IsNullOrWhiteSpace(request.BaseId) ? null : request.BaseId.Trim();

        SharpCoreDB.Server.Core.Tenancy.DatabaseBackupInfo backup;
        switch (kind.ToLowerInvariant())
        {
            case SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService.FullKind:
                backup = await service.CreateAsync(request.Database, context.CancellationToken).ConfigureAwait(false);
                break;
            case SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService.DifferentialKind:
                if (baseId is null)
                {
                    throw new RpcException(new Status(
                        StatusCode.InvalidArgument,
                        "A differential backup requires base_id: the full backup it is measured against."));
                }

                backup = await service.CreateDifferentialAsync(request.Database, baseId, context.CancellationToken).ConfigureAwait(false);
                break;
            case SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService.IncrementalKind:
                backup = await service.CreateIncrementalAsync(request.Database, baseId, context.CancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new RpcException(new Status(
                    StatusCode.InvalidArgument,
                    $"Unknown backup kind '{kind}'. Use full, differential or incremental."));
        }

        return new StartBackupResponse { Backup = ToProto(backup) };
    }

    /// <summary>
    /// Lists the backups on disk, newest first (issue #572), mirroring <c>GET /api/v1/backup/list</c>.
    /// </summary>
    public override Task<ListBackupsResponse> ListBackups(ListBackupsRequest request, ServerCallContext context)
    {
        var filter = string.IsNullOrWhiteSpace(request.Database) ? null : request.Database;
        var backups = new SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService(_databaseRegistry).List(filter);

        var response = new ListBackupsResponse();
        foreach (var backup in backups)
        {
            response.Backups.Add(ToProto(backup));
        }

        return Task.FromResult(response);
    }

    /// <summary>
    /// Restores a full backup over a hosted database over gRPC (issue #572), mirroring
    /// <c>POST /api/v1/backup/restore</c>. Administrator only — it replaces the live database files.
    /// </summary>
    public override async Task<RestoreBackupResponse> RestoreBackup(RestoreBackupRequest request, ServerCallContext context)
    {
        SharpCoreDB.Server.Core.Tenancy.DatabaseRestoreInfo result;
        try
        {
            result = await new SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService(_databaseRegistry)
                .RestoreAsync(request.Database, request.BackupId, context.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (SharpCoreDB.Server.Core.Tenancy.BackupIntegrityException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }

        return new RestoreBackupResponse
        {
            Result = new RestoreInfo
            {
                Database = result.Database,
                BackupId = result.BackupId,
                RestoredPath = result.RestoredPath,
                BytesRestored = result.BytesRestored,
                Validated = result.Validated,
                RolledBack = result.RolledBack,
                ChecksumVerified = result.ChecksumVerified,
            },
        };
    }

    /// <summary>
    /// Verifies a backup's integrity over gRPC (audit #10), mirroring <c>GET /api/v1/backup/verify</c>: checks the
    /// stored payload's SHA-256 and, unless <c>skip_test_restore</c> is true, restores it into a temporary path and
    /// opens it read-only. Administrator only; never touches the live database.
    /// </summary>
    public override async Task<VerifyBackupResponse> VerifyBackup(VerifyBackupRequest request, ServerCallContext context)
    {
        try
        {
            var result = await new SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService(_databaseRegistry)
                .VerifyAsync(request.Database, request.BackupId, testRestore: !request.SkipTestRestore, context.CancellationToken)
                .ConfigureAwait(false);

            return new VerifyBackupResponse { Result = ToProto(result) };
        }
        catch (SharpCoreDB.Server.Core.Tenancy.BackupIntegrityException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    private static BackupInfo ToProto(SharpCoreDB.Server.Core.Tenancy.DatabaseBackupInfo backup) =>
        new()
        {
            Id = backup.Id,
            Database = backup.Database,
            Kind = backup.Kind,
            BaseId = backup.BaseId ?? string.Empty,
            ContentSha256 = backup.ContentSha256 ?? string.Empty,
            CreatedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(backup.CreatedUtc),
            SizeBytes = backup.SizeBytes,
            Path = backup.Path,
        };

    private static BackupVerification ToProto(SharpCoreDB.Server.Core.Tenancy.DatabaseBackupVerification verification) =>
        new()
        {
            Database = verification.Database,
            BackupId = verification.BackupId,
            Kind = verification.Kind,
            ChecksumPresent = verification.ChecksumPresent,
            ChecksumVerified = verification.ChecksumVerified,
            TestRestoreValidated = verification.TestRestoreValidated,
        };

    private static MetricData BuildMetric(
        string name,
        MetricType type,
        double value,
        Google.Protobuf.WellKnownTypes.Timestamp timestamp)
    {
        var metric = new MetricData { Name = name, Type = type };
        metric.Points.Add(new MetricPoint { Timestamp = timestamp, Value = value });
        return metric;
    }

    /// <summary>
    /// Builds the explicit <c>UNIMPLEMENTED</c> status used by the RPCs the proto still declares but the server does
    /// not implement in 2.3.x (issue #555). The message distinguishes "not built yet" from a wrong call; before this,
    /// every such RPC answered with an empty status detail.
    /// </summary>
    /// <summary>
    /// Finds the session that holds the database's storage transaction, so a recorded conflict can name it
    /// (issue #573). Returns <c>null</c> when no other session on the same database holds one — the engine refused
    /// for another reason, and guessing a holder would be worse than saying nothing.
    /// </summary>
    /// <param name="blocked">The session that was refused.</param>
    /// <returns>The holding session's id, or <c>null</c>.</returns>
    private string? FindTransactionHolder(ClientSession blocked)
    {
        foreach (var candidate in _sessionManager.GetActiveSessions())
        {
            if (!candidate.SessionId.Equals(blocked.SessionId, StringComparison.Ordinal) &&
                candidate.HasActiveTransaction &&
                ReferenceEquals(candidate.DatabaseInstance, blocked.DatabaseInstance))
            {
                return candidate.SessionId;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public override Task Subscribe(
        SubscribeRequest request,
        IServerStreamWriter<ChangeNotification> responseStream,
        ServerCallContext context) =>
        SubscribeCoreAsync(request, responseStream, context);

    /// <inheritdoc />
    public override Task SubscribeChanges(
        SubscribeRequest request,
        IServerStreamWriter<ChangeNotification> responseStream,
        ServerCallContext context) =>
        SubscribeCoreAsync(request, responseStream, context);

    private async Task SubscribeCoreAsync(
        SubscribeRequest request,
        IServerStreamWriter<ChangeNotification> responseStream,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);

        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        if (!RbacService.HasPermission(session.Role, Permission.Read))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Read permission is required to subscribe to changes."));
        }

        var database = session.DatabaseInstance;
        if (!string.IsNullOrWhiteSpace(request.DatabaseName) &&
            !string.Equals(request.DatabaseName.Trim(), database.Configuration.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new RpcException(new Status(
                StatusCode.PermissionDenied,
                $"Session '{request.SessionId}' is bound to database '{database.Configuration.Name}'."));
        }

        if (!database.Changes.Enabled)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Change notifications are disabled on this server."));
        }

        if (string.IsNullOrWhiteSpace(request.TableName) && string.IsNullOrWhiteSpace(request.Query))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A table name or query is required to subscribe."));
        }

        var descriptor = new ChangeSubscriptionDescriptor
        {
            SessionId = session.SessionId,
            TenantId = session.TenantId,
            TableName = string.IsNullOrWhiteSpace(request.TableName) ? null : request.TableName.Trim(),
            Query = string.IsNullOrWhiteSpace(request.Query) ? null : request.Query.Trim(),
            Operations = ParseChangeOperations(request.Operations),
            Columns = request.Columns.Count > 0 ? [.. request.Columns] : null,
            Predicate = string.IsNullOrWhiteSpace(request.Predicate) ? null : request.Predicate,
            ResumeCommitSeq = request.ResumeCommitSeq,
        };

        using var subscription = database.Changes.Subscribe(descriptor);
        var heartbeat = TimeSpan.FromSeconds(Math.Max(1, database.Changes.Options.HeartbeatSeconds));
        try
        {
            while (!context.CancellationToken.IsCancellationRequested)
            {
                if (subscription.ConsumeResyncRequired())
                {
                    await responseStream.WriteAsync(new ChangeNotification
                    {
                        CommitSeq = database.Changes.CurrentCommitSequence,
                        Database = database.Configuration.Name,
                        Operation = "ResyncRequired",
                        SubscriptionId = subscription.Id,
                        ResyncRequired = true,
                        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    }, context.CancellationToken).ConfigureAwait(false);
                }

                var hasData = false;
                using (var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken))
                {
                    heartbeatCts.CancelAfter(heartbeat);
                    try
                    {
                        hasData = await subscription.Reader.WaitToReadAsync(heartbeatCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                    {
                        await responseStream.WriteAsync(new ChangeNotification
                        {
                            CommitSeq = database.Changes.CurrentCommitSequence,
                            Database = database.Configuration.Name,
                            Operation = "Heartbeat",
                            SubscriptionId = subscription.Id,
                            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }, context.CancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!hasData)
                {
                    break;
                }

                while (subscription.Reader.TryRead(out var change))
                {
                    await responseStream.WriteAsync(ToProto(change, subscription.Id), context.CancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            database.Changes.Unsubscribe(subscription.Id, session.SessionId);
        }
    }

    /// <inheritdoc />
    public override Task<UnsubscribeResponse> Unsubscribe(UnsubscribeRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return UnsubscribeCoreAsync(request, context);
    }

    private async Task<UnsubscribeResponse> UnsubscribeCoreAsync(
        UnsubscribeRequest request,
        ServerCallContext context)
    {
        var session = await _sessionManager.GetSessionAsync(request.SessionId, context.CancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid session"));
        }

        var removed = session.DatabaseInstance.Changes.Unsubscribe(request.SubscriptionId, session.SessionId);
        return new UnsubscribeResponse { Success = removed };
    }

    private static ChangeOperationKinds ParseChangeOperations(string? operations)
    {
        if (string.IsNullOrWhiteSpace(operations))
        {
            return ChangeOperationKinds.All;
        }

        var kinds = ChangeOperationKinds.None;
        foreach (var part in operations.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            kinds |= part.ToLowerInvariant() switch
            {
                "insert" or "create" => ChangeOperationKinds.Insert,
                "update" => ChangeOperationKinds.Update,
                "delete" => ChangeOperationKinds.Delete,
                "truncate" => ChangeOperationKinds.Truncate,
                "ddl" => ChangeOperationKinds.Ddl,
                "all" => ChangeOperationKinds.All,
                _ => ChangeOperationKinds.None,
            };
        }

        return kinds == ChangeOperationKinds.None ? ChangeOperationKinds.All : kinds;
    }

    private static ChangeNotification ToProto(ChangeEvent change, string subscriptionId)
    {
        var notification = new ChangeNotification
        {
            CommitSeq = change.CommitSeq,
            Database = change.Database,
            TableName = change.Table,
            Operation = change.Operation.ToString(),
            PrimaryKey = change.PrimaryKey ?? string.Empty,
            SubscriptionId = subscriptionId,
            TimestampUnixMs = new DateTimeOffset(DateTime.SpecifyKind(change.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
            OriginNode = change.OriginNode,
            TenantId = change.TenantId,
        };

        AddValues(notification.OldValues, change.OldValues);
        AddValues(notification.NewValues, change.NewValues);
        return notification;
    }

    private static void AddValues(
        IDictionary<string, string> target,
        IReadOnlyDictionary<string, object?>? source)
    {
        if (source is null)
        {
            return;
        }

        foreach (var (key, value) in source)
        {
            target[key] = value is null or DBNull
                ? string.Empty
                : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    private static RpcException NotImplemented(string method) =>
        new(new Status(
            StatusCode.Unimplemented,
            $"{method} is not implemented in SharpCoreDB 2.3.x. Use ExecuteQuery/ExecuteNonQuery for statements, " +
            "GetSchema for metadata, and BeginTransaction/CommitTransaction/RollbackTransaction for transactions."));

    /// <inheritdoc />
    public override Task<BatchResponse> ExecuteBatch(BatchRequest request, ServerCallContext context) =>
        throw NotImplemented("ExecuteBatch");

    /// <inheritdoc />
    public override Task<PrepareResponse> PrepareStatement(PrepareRequest request, ServerCallContext context) =>
        throw NotImplemented("PrepareStatement");

    /// <inheritdoc />
    public override Task ExecutePrepared(ExecutePreparedRequest request, IServerStreamWriter<QueryResponse> responseStream, ServerCallContext context) =>
        throw NotImplemented("ExecutePrepared");

    /// <inheritdoc />
    public override Task<ClosePreparedResponse> ClosePrepared(ClosePreparedRequest request, ServerCallContext context) =>
        throw NotImplemented("ClosePrepared");

    /// <inheritdoc />
    public override Task VectorSearchBatch(VectorSearchBatchRequest request, IServerStreamWriter<VectorSearchResponse> responseStream, ServerCallContext context) =>
        throw NotImplemented("VectorSearchBatch");

    /// <inheritdoc />
    public override Task<CreateTableResponse> CreateTable(CreateTableRequest request, ServerCallContext context) =>
        throw NotImplemented("CreateTable");

    /// <inheritdoc />
    public override Task<AlterTableResponse> AlterTable(AlterTableRequest request, ServerCallContext context) =>
        throw NotImplemented("AlterTable");

    /// <inheritdoc />
    public override Task<DropTableResponse> DropTable(DropTableRequest request, ServerCallContext context) =>
        throw NotImplemented("DropTable");

    /// <inheritdoc />
    public override Task<CreateIndexResponse> CreateIndex(CreateIndexRequest request, ServerCallContext context) =>
        throw NotImplemented("CreateIndex");

    /// <inheritdoc />
    public override Task<DropIndexResponse> DropIndex(DropIndexRequest request, ServerCallContext context) =>
        throw NotImplemented("DropIndex");

    /// <inheritdoc />
    public override Task GraphTraverse(GraphTraverseRequest request, IServerStreamWriter<GraphTraverseResponse> responseStream, ServerCallContext context) =>
        throw NotImplemented("GraphTraverse");

    /// <inheritdoc />
    public override Task<GraphShortestPathResponse> GraphShortestPath(GraphShortestPathRequest request, ServerCallContext context) =>
        throw NotImplemented("GraphShortestPath");

    /// <inheritdoc />
    public override Task<AnalyticsResponse> ExecuteAnalytics(AnalyticsRequest request, ServerCallContext context) =>
        throw NotImplemented("ExecuteAnalytics");

    /// <summary>
    /// Runs a synchronous engine call with the request timeout and the call's cancellation token applied, so the RPC
    /// returns a <see cref="StatusCode.DeadlineExceeded"/> / <see cref="StatusCode.Cancelled"/> status promptly
    /// instead of pinning a worker until a long-running statement completes (issue #556).
    /// </summary>
    internal static async Task<T> ExecuteWithTimeoutAsync<T>(
        Func<T> operation,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var work = Task.Run(operation, CancellationToken.None);

        if (timeoutMs > 0)
        {
            try
            {
                return await work.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, $"Query exceeded the {timeoutMs} ms timeout."));
            }
            catch (OperationCanceledException)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "Query was cancelled."));
            }
        }

        try
        {
            return await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "Query was cancelled."));
        }
    }

    // Helper methods
    /// <summary>
    /// Converts a protocol <see cref="ParameterValue"/> to its CLR representation,
    /// mirroring the client-side <c>ConvertParameter</c> in reverse.
    /// </summary>
    private static object? ToClrValue(ParameterValue pv)
    {
        if (pv is null)
        {
            return null;
        }

        return pv.ValueCase switch
        {
            ParameterValue.ValueOneofCase.IntValue => pv.IntValue,
            ParameterValue.ValueOneofCase.LongValue => pv.LongValue,
            ParameterValue.ValueOneofCase.DoubleValue => pv.DoubleValue,
            ParameterValue.ValueOneofCase.StringValue => pv.StringValue,
            ParameterValue.ValueOneofCase.BytesValue => pv.BytesValue.ToByteArray(),
            ParameterValue.ValueOneofCase.BoolValue => pv.BoolValue,
            ParameterValue.ValueOneofCase.TimestampValue => pv.TimestampValue.ToDateTime(),
            ParameterValue.ValueOneofCase.GuidValue => Guid.TryParse(pv.GuidValue, out var guid) ? guid : pv.GuidValue,
            ParameterValue.ValueOneofCase.UlidValue => pv.UlidValue,
            ParameterValue.ValueOneofCase.VectorValue => pv.VectorValue.Values.ToArray(),
            ParameterValue.ValueOneofCase.RowrefValue => pv.RowrefValue,
            _ => null,
        };
    }

    /// <summary>
    /// Converts a protocol parameter map to the <c>Dictionary&lt;string, object?&gt;</c>
    /// expected by the <see cref="SharpCoreDB.Interfaces.IDatabase"/> overloads.
    /// </summary>
    private static Dictionary<string, object?> ToParameterDictionary(Google.Protobuf.Collections.MapField<string, ParameterValue> parameters)
    {
        var dict = new Dictionary<string, object?>();
        if (parameters is null)
        {
            return dict;
        }

        foreach (var kvp in parameters)
        {
            dict[kvp.Key] = ToClrValue(kvp.Value);
        }

        return dict;
    }

    private static ParameterValue MapParameterValue(object? value)
    {
        var paramValue = new ParameterValue();

        switch (value)
        {
            case null:
                break;
            case int intValue:
                paramValue.IntValue = intValue;
                break;
            case long longValue:
                paramValue.LongValue = longValue;
                break;
            case double doubleValue:
                paramValue.DoubleValue = doubleValue;
                break;
            case string stringValue:
                paramValue.StringValue = stringValue;
                break;
            case byte[] bytesValue:
                paramValue.BytesValue = ByteString.CopyFrom(bytesValue);
                break;
            case bool boolValue:
                paramValue.BoolValue = boolValue;
                break;
            case DateTime dateTimeValue:
                paramValue.TimestampValue = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(dateTimeValue.ToUniversalTime());
                break;
            case Guid guidValue:
                paramValue.GuidValue = guidValue.ToString();
                break;
            case float[] vectorValue:
                paramValue.VectorValue = new VectorValue();
                paramValue.VectorValue.Values.AddRange(vectorValue);
                break;
            default:
                paramValue.StringValue = value?.ToString() ?? "";
                break;
        }

        return paramValue;
    }

    /// <summary>
    /// Converts a DML statement to a COUNT(*) query to estimate affected rows.
    /// Handles DELETE FROM table WHERE ... and UPDATE table SET ... WHERE ...
    /// </summary>
    private static string ConvertToCountQuery(string sql)
    {
        var trimmed = sql.Trim();
        var upper = trimmed.ToUpperInvariant();

        // DELETE FROM table WHERE ...  →  SELECT COUNT(*) FROM table WHERE ...
        if (upper.StartsWith("DELETE"))
        {
            var fromIdx = upper.IndexOf("FROM", StringComparison.Ordinal);
            if (fromIdx >= 0)
                return "SELECT COUNT(*) " + trimmed[fromIdx..];
        }

        // UPDATE table SET col=val WHERE ...  →  SELECT COUNT(*) FROM table WHERE ...
        if (upper.StartsWith("UPDATE"))
        {
            var setIdx = upper.IndexOf(" SET ", StringComparison.Ordinal);
            var whereIdx = upper.IndexOf("WHERE", StringComparison.Ordinal);
            if (setIdx > 0)
            {
                var tablePart = trimmed[6..setIdx].Trim(); // between UPDATE and SET
                var wherePart = whereIdx > 0 ? trimmed[whereIdx..] : "";
                return $"SELECT COUNT(*) FROM {tablePart} {wherePart}";
            }
        }

        return "SELECT 0";
    }

    private void EmitConnectEvent(
        string principal,
        string tenantId,
        string databaseName,
        bool isAllowed,
        string code,
        string reason)
    {
        _securityAuditService.Emit(new TenantSecurityAuditEvent(
            TimestampUtc: DateTime.UtcNow,
            EventType: isAllowed ? TenantSecurityEventType.ConnectSucceeded : TenantSecurityEventType.ConnectDenied,
            TenantId: string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId,
            DatabaseName: databaseName,
            Principal: principal,
            Protocol: "gRPC",
            IsAllowed: isAllowed,
            DecisionCode: code,
            Reason: reason));
    }

    /// <summary>
    /// Records a row-level security policy evaluation as a security audit event (issue #576).
    /// </summary>
    /// <param name="session">The session whose query/write the policy evaluated.</param>
    /// <param name="isAllowed">Whether the operation proceeded (a filtered read is allowed; a denied write is not).</param>
    /// <param name="code">The decision code.</param>
    /// <param name="reason">A human-readable explanation.</param>
    private void EmitRowPolicyEvent(ClientSession session, bool isAllowed, string code, string reason)
    {
        _securityAuditService.Emit(new TenantSecurityAuditEvent(
            TimestampUtc: DateTime.UtcNow,
            EventType: TenantSecurityEventType.RowLevelPolicy,
            TenantId: string.IsNullOrWhiteSpace(session.TenantId) ? "default" : session.TenantId,
            DatabaseName: session.DatabaseInstance.Configuration.Name,
            Principal: string.IsNullOrWhiteSpace(session.UserName) ? UnknownIdentity : session.UserName,
            Protocol: "gRPC",
            IsAllowed: isAllowed,
            DecisionCode: code,
            Reason: reason));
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
}
