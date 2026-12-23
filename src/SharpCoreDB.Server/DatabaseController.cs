// <copyright file="DatabaseController.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SharpCoreDB.Server.Core;

using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;
using System.Diagnostics;
using System.Globalization;

namespace SharpCoreDB.Server;

/// <summary>
/// REST API controller for SharpCoreDB operations (tertiary protocol).
/// Provides HTTP/JSON endpoints for database access.
/// C# 15: Primary constructor, pattern matching, collection expressions.
/// </summary>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class DatabaseController(
    DatabaseRegistry databaseRegistry,
    SessionManager sessionManager,
    UserAuthenticationService authService,
    TenantAccessAuditStore tenantAccessAuditStore,
    TenantSecurityAuditStore tenantSecurityAuditStore,
    TenantAuthorizationPolicyService tenantAuthorizationPolicyService,
    TenantQuotaEnforcementService tenantQuotaEnforcementService,
    MetricsCollector metricsCollector,
    HealthCheckService healthCheckService,
    StartupState startupState,
    ILogger<DatabaseController> logger,
    DatabaseAuthorizationService? databaseAuthorizationService = null) : ControllerBase
{
    private static readonly Stopwatch ServerUptime = Stopwatch.StartNew();

    /// <summary>
    /// Executes a SQL query and returns results as JSON.
    /// </summary>
    [HttpPost("query")]
    [Authorize(Roles = "admin,writer,reader")]
    [ProducesResponseType(typeof(QueryResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    [ProducesResponseType(typeof(ErrorResponse), 500)]
    public async Task<IActionResult> ExecuteQueryAsync(
        [FromBody] QueryRequest request,
        CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();

        if (string.IsNullOrWhiteSpace(request.Sql))
        {
            return BadRequest(new ErrorResponse { Error = "SQL is required", Code = "INVALID_SQL", Details = "Query SQL cannot be empty" });
        }

        if (!RequestLimits.IsStatementLengthAllowed(request.Sql))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "SQL statement is too long",
                Code = RequestLimits.StatementTooLongCode,
                Details = $"Statements are limited to {RequestLimits.MaxStatementLength} characters",
            });
        }

        var (db, session, error) = await ResolveSessionAsync(request.Database, DatabasePermission.Select, cancellationToken);
        if (error is not null) return error;

        try
        {
            using var dialectScope = session.PushDialect();
            await tenantQuotaEnforcementService
                .EnsureRequestQuotaAsync(session.TenantId, "REST/query", cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await using var connection = await db.GetConnectionAsync(cancellationToken);

            // Issue #573: a REST query is work the server is executing too, so it belongs in the activity snapshot.
            using var activity = ManagementActivityRegistry.Begin(
                session.SessionId,
                db.Configuration.Name,
                session.UserName,
                request.Sql);

            var result = connection.Database.ExecuteQuery(request.Sql, request.Parameters ?? []);

            var resolvedColumns = QueryResultColumns.Resolve(request.Sql, connection.Database, result);
            ColumnInfo[] columns = [.. resolvedColumns.Select((column, ordinal) => new ColumnInfo
            {
                Name = column.Name,
                Type = column.ClrType,
                Nullable = true,
                Ordinal = ordinal,
            })];

            object?[][] rows;
            if (result.Count > 0)
            {
                var keys = result[0].Keys.ToArray();
                rows = result.Select(row =>
                    keys.Select(k => row.GetValueOrDefault(k)).ToArray()
                ).ToArray();
            }
            else
            {
                rows = [];
            }

            var elapsed = Stopwatch.GetElapsedTime(start);
            metricsCollector.RecordSuccessfulRequest("REST/query", elapsed.TotalMilliseconds, request.Sql.Length, 0, result.Count);

            return Ok(new QueryResponse
            {
                Columns = columns,
                Rows = rows,
                RowsAffected = result.Count,
                ExecutionTimeMs = elapsed.TotalMilliseconds,
            });
        }
        catch (TenantQuotaExceededException ex)
        {
            metricsCollector.RecordFailedRequest("REST/query", ex.Code);
            return StatusCode(429, new ErrorResponse { Error = ex.Message, Code = ex.Code, Details = "Tenant quota exceeded" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "REST query failed ({StatementClass}, {StatementLength} chars)", ClassifyStatement(request.Sql), request.Sql.Length);
            metricsCollector.RecordFailedRequest("REST/query", "QUERY_ERROR");
            return StatusCode(500, new ErrorResponse { Error = "Query execution failed", Code = "QUERY_ERROR", Details = ex.Message });
        }
        finally
        {
            await sessionManager.RemoveSessionAsync(session.SessionId, cancellationToken);
        }
    }

    /// <summary>
    /// Executes a non-query SQL statement (INSERT/UPDATE/DELETE/CREATE).
    /// </summary>
    [HttpPost("execute")]
    [Authorize(Roles = "admin,writer")]
    [ProducesResponseType(typeof(ExecuteResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    [ProducesResponseType(typeof(ErrorResponse), 500)]
    public async Task<IActionResult> ExecuteNonQueryAsync(
        [FromBody] ExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();

        // Hardening (bug fix): /execute accepted an empty statement and let the engine throw, so a client
        // mistake surfaced as a 500 with an internal message instead of the 400 /query already returned.
        if (string.IsNullOrWhiteSpace(request.Sql))
        {
            return BadRequest(new ErrorResponse { Error = "SQL is required", Code = "INVALID_SQL", Details = "Statement SQL cannot be empty" });
        }

        if (!RequestLimits.IsStatementLengthAllowed(request.Sql))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "SQL statement is too long",
                Code = RequestLimits.StatementTooLongCode,
                Details = $"Statements are limited to {RequestLimits.MaxStatementLength} characters",
            });
        }

        var (db, session, error) = await ResolveSessionAsync(request.Database, DatabasePermission.Insert, cancellationToken);
        if (error is not null) return error;

        try
        {
            using var dialectScope = session.PushDialect();
            await tenantQuotaEnforcementService
                .EnsureRequestQuotaAsync(session.TenantId, "REST/execute", cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await tenantQuotaEnforcementService
                .EnsureStorageQuotaAsync(
                    session.TenantId,
                    session.DatabaseInstance.Configuration.DatabasePath,
                    "REST/execute",
                    cancellationToken)
                .ConfigureAwait(false);

            await using var connection = await db.GetConnectionAsync(cancellationToken);

            // Issue #573: a REST write is work the server is executing too, so it belongs in the activity snapshot.
            using var activity = ManagementActivityRegistry.Begin(
                session.SessionId,
                db.Configuration.Name,
                session.UserName,
                request.Sql);

            connection.Database.ExecuteSQL(request.Sql);

            // The rows the statement changed, as the gRPC ExecuteNonQuery and the ADO.NET provider report them.
            var rowsAffected = connection.Database.GetLastChanges();
            var elapsed = Stopwatch.GetElapsedTime(start);

            metricsCollector.RecordSuccessfulRequest("REST/execute", elapsed.TotalMilliseconds, request.Sql.Length, 0);

            return Ok(new ExecuteResponse
            {
                RowsAffected = rowsAffected,
                ExecutionTimeMs = elapsed.TotalMilliseconds,
            });
        }
        catch (TenantQuotaExceededException ex)
        {
            metricsCollector.RecordFailedRequest("REST/execute", ex.Code);
            return StatusCode(429, new ErrorResponse { Error = ex.Message, Code = ex.Code, Details = "Tenant quota exceeded" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "REST execute failed ({StatementClass}, {StatementLength} chars)", ClassifyStatement(request.Sql), request.Sql.Length);
            metricsCollector.RecordFailedRequest("REST/execute", "EXECUTE_ERROR");
            return StatusCode(500, new ErrorResponse { Error = "Execute failed", Code = "EXECUTE_ERROR", Details = ex.Message });
        }
        finally
        {
            await sessionManager.RemoveSessionAsync(session.SessionId, cancellationToken);
        }
    }

    /// <summary>
    /// Executes a batch of SQL statements using ExecuteBatchSQL for storage persistence.
    /// </summary>
    [HttpPost("batch")]
    [Authorize(Roles = "admin,writer")]
    [ProducesResponseType(typeof(BatchResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    [ProducesResponseType(typeof(ErrorResponse), 500)]
    public async Task<IActionResult> ExecuteBatchAsync(
        [FromBody] BatchRequest request,
        CancellationToken cancellationToken = default)
    {
        var start = Stopwatch.GetTimestamp();

        if (request.Statements is not { Length: > 0 })
        {
            return BadRequest(new ErrorResponse { Error = "No statements", Code = "EMPTY_BATCH", Details = "Batch requires at least one statement" });
        }

        if (!RequestLimits.IsBatchAllowed(request.Statements))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "Batch is too large",
                Code = RequestLimits.BatchTooLargeCode,
                Details = $"A batch accepts at most {RequestLimits.MaxBatchStatements} statements and {RequestLimits.MaxBatchLength} characters",
            });
        }

        var (db, session, error) = await ResolveSessionAsync(request.Database, DatabasePermission.Insert, cancellationToken);
        if (error is not null) return error;

        try
        {
            using var dialectScope = session.PushDialect();
            await tenantQuotaEnforcementService
                .EnsureRequestQuotaAsync(
                    session.TenantId,
                    "REST/batch",
                    batchSize: request.Statements.Length,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await tenantQuotaEnforcementService
                .EnsureStorageQuotaAsync(
                    session.TenantId,
                    session.DatabaseInstance.Configuration.DatabasePath,
                    "REST/batch",
                    cancellationToken)
                .ConfigureAwait(false);

            await using var connection = await db.GetConnectionAsync(cancellationToken);
            connection.Database.ExecuteBatchSQL(request.Statements);
            var elapsed = Stopwatch.GetElapsedTime(start);

            metricsCollector.RecordSuccessfulRequest("REST/batch", elapsed.TotalMilliseconds, 0, 0);

            return Ok(new BatchResponse
            {
                StatementsExecuted = request.Statements.Length,
                TotalExecutionTimeMs = elapsed.TotalMilliseconds,
                Success = true,
            });
        }
        catch (TenantQuotaExceededException ex)
        {
            metricsCollector.RecordFailedRequest("REST/batch", ex.Code);
            return StatusCode(429, new ErrorResponse { Error = ex.Message, Code = ex.Code, Details = "Tenant quota exceeded" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "REST batch failed ({Count} statements)", request.Statements.Length);
            metricsCollector.RecordFailedRequest("REST/batch", "BATCH_ERROR");
            return StatusCode(500, new ErrorResponse { Error = "Batch execution failed", Code = "BATCH_ERROR", Details = ex.Message });
        }
        finally
        {
            await sessionManager.RemoveSessionAsync(session.SessionId, cancellationToken);
        }
    }

    /// <summary>
    /// Gets database schema information (tables, columns, constraints and — on request — the round-trip DDL).
    /// </summary>
    /// <param name="database">Database to describe; defaults to <c>master</c>.</param>
    /// <param name="includeScripts">Whether to include a <c>CREATE TABLE</c> script per table (issue #574).</param>
    /// <param name="includeProcedures">Whether to include the stored procedures of the database (issue #658).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("schema")]
    [ProducesResponseType(typeof(SchemaResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> GetSchemaAsync(
        [FromQuery] string? database = null,
        [FromQuery] bool includeScripts = false,
        [FromQuery] bool includeProcedures = false,
        CancellationToken cancellationToken = default)
    {
        var databaseName = database ?? "master";

        // Hardening: a schema is database content, so it goes through the same two-layer authorization as a read
        // (tenant policy + per-database grants). The endpoint used to resolve the database straight from the
        // registry, so any authenticated principal could read another tenant's table names, columns, keys and DDL.
        var (db, session, error) = await ResolveSessionAsync(databaseName, DatabasePermission.Select, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        try
        {
            await using var connection = await db.GetConnectionAsync(cancellationToken);
            var metadata = includeScripts ? connection.Database as SharpCoreDB.Interfaces.IMetadataProvider : null;

            // Query actual table list and columns from the same reader the gRPC GetSchema RPC uses, so the two
            // protocols cannot describe the same database differently. Up to now the REST endpoint returned every
            // table with an empty column list (issue #546 follow-up).
            var tableInfos = SchemaCatalog.ReadTables(connection.Database)
                .Select(table => new RestTableInfo
                {
                    Name = table.Name,
                    Schema = SchemaCatalog.SchemaOf(table.Name),
                    Type = table.Type,
                    RowIdColumn = table.RowIdColumn,
                    Columns = [.. table.Columns.Select((column, ordinal) => new ColumnInfo
                    {
                        Name = column.Name,
                        Type = column.TypeName,
                        Nullable = column.IsNullable,
                        Ordinal = ordinal,
                        IsPrimaryKey = column.IsPrimaryKey,
                        IsUnique = column.IsUnique,
                        IsAutoIncrement = column.IsAutoIncrement,
                        DefaultValue = column.DefaultValue,
                        DefaultExpression = column.DefaultExpression,
                        IsGenerated = column.IsGenerated,
                        GenerationExpression = column.GenerationExpression,
                        GeneratedStorage = column.GeneratedStorage,
                        IsIdentity = column.IsIdentity,
                        IdentityGeneration = column.IdentityGeneration,
                        IdentityStart = column.IdentityStart,
                        IdentityIncrement = column.IdentityIncrement,
                    })],
                    // Issue #574: a REST client could learn that a table exists and nothing about its keys, foreign
                    // keys or checks, which is why SCDMS had to mark its DDL approximate.
                    Constraints = [.. table.Constraints.Select(ToRestConstraint)],
                    CreateTableScript = metadata?.GetCreateTableScript(table.Name),
                })
                .ToArray();

            return Ok(new SchemaResponse
            {
                Database = databaseName,
                Tables = tableInfos,
                Schemas = [.. SchemaCatalog.ReadSchemas(connection.Database)],
                // Issue #658: procedures are a catalog object like a view, so the REST payload can carry them too —
                // opt-in, because the bodies are of no interest to a client that only wants tables.
                Procedures = includeProcedures
                    ? [.. SchemaCatalog.ReadProcedures(connection.Database).Select(procedure => new RestProcedureInfo
                    {
                        Name = procedure.Name,
                        Body = procedure.Body,
                        Parameters = [.. procedure.Parameters.Select(parameter => new RestProcedureParameterInfo
                        {
                            Name = parameter.Name,
                            TypeName = parameter.TypeName,
                            Mode = SchemaCatalog.ToProtocolParameterMode(parameter.Mode),
                        })],
                    })]
                    : [],
                LastUpdated = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Schema retrieval failed for '{Database}'", LogText.OneLine(databaseName));
            return StatusCode(500, new ErrorResponse { Error = "Schema retrieval failed", Code = "SCHEMA_ERROR", Details = ex.Message });
        }
        finally
        {
            if (session is not null)
            {
                await sessionManager.RemoveSessionAsync(session.SessionId, cancellationToken);
            }
        }
    }

    private static RestConstraintInfo ToRestConstraint(SharpCoreDB.DataStructures.ConstraintDescriptor constraint) => new()
    {
        Name = constraint.Name,
        Type = constraint.SqlName,
        Columns = [.. constraint.Columns],
        Expression = constraint.Expression,
        ReferencedTable = constraint.ReferencedTable,
        ReferencedColumns = [.. constraint.ReferencedColumns.Where(column => !string.IsNullOrWhiteSpace(column))],
        ReferencedConstraint = constraint.ReferencedConstraint,
        OnUpdate = constraint.OnUpdate,
        OnDelete = constraint.OnDelete,
    };

    /// <summary>
    /// Lists all hosted databases.
    /// </summary>
    [HttpGet("databases")]
    [ProducesResponseType(typeof(DatabaseListResponse), 200)]
    public IActionResult ListDatabases()
    {
        // Hardening: the list is filtered by the same tenant/grant policy as a read, so a reader in one tenant
        // cannot enumerate the other tenants' database names.
        var visible = tenantAuthorizationPolicyService.FilterAccessibleDatabases(
            User,
            databaseRegistry.DatabaseNames,
            protocol: "REST",
            operation: HttpContext.Request.Path);

        var databases = visible.Select(name =>
        {
            var db = databaseRegistry.GetDatabase(name);
            return new DatabaseInfo
            {
                Name = name,
                IsSystemDatabase = db?.Configuration.IsSystemDatabase ?? false,
                IsReadOnly = db?.Configuration.IsReadOnly ?? false,
            };
        }).ToArray();

        return Ok(new DatabaseListResponse { Databases = databases });
    }

    /// <summary>
    /// Authenticates a user and returns a JWT bearer token.
    /// </summary>
    [HttpPost("auth/login")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(LoginResponse), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 401)]
    public IActionResult Login([FromBody] LoginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Unauthorized(new ErrorResponse
            {
                Error = "Invalid credentials",
                Code = "INVALID_CREDENTIALS",
                Details = "Username and password are required",
            });
        }

        var sessionId = Guid.NewGuid().ToString();
        var result = authService.Authenticate(request.Username, request.Password, sessionId);

        if (result.IsThrottled)
        {
            // Hardening: a locked-out principal answers 429 with Retry-After instead of another 401, so a
            // legitimate client knows to back off and a password guesser gains nothing per attempt.
            Response.Headers.RetryAfter = result.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);

            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new ErrorResponse
                {
                    Error = "Too many failed login attempts",
                    Code = "LOGIN_THROTTLED",
                    Details = $"Retry after {result.RetryAfterSeconds} seconds",
                });
        }

        if (!result.IsAuthenticated)
        {
            return Unauthorized(new ErrorResponse
            {
                Error = "Invalid credentials",
                Code = "INVALID_CREDENTIALS",
                Details = result.ErrorMessage ?? "Authentication failed",
            });
        }

        logger.LogInformation("REST login succeeded for user '{Username}' (role={Role})",
            LogText.OneLine(request.Username), result.Role);

        return Ok(new LoginResponse
        {
            Token = result.Token,
            Role = result.Role.ToString().ToLowerInvariant(),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
        });
    }

    /// <summary>
    /// Gets server health and statistics. No authentication required.
    /// </summary>
    [HttpGet("health")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(HealthResponse), 200)]
    [ProducesResponseType(typeof(HealthResponse), 503)]
    public IActionResult GetHealth()
    {
        if (!startupState.IsReady)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new HealthResponse
            {
                Status = startupState.ErrorMessage is null ? "starting" : "failed",
                Timestamp = DateTimeOffset.UtcNow,
                Version = "1.7.0",
                ActiveConnections = 0,
                ActiveSessions = 0,
                TotalDatabases = databaseRegistry.DatabaseNames.Count,
                DatabasesOnline = 0,
                ErrorRatePercent = 0,
                // Hardening: this endpoint is anonymous. The startup failure text is an exception message
                // (database name and path), so the payload carries a stable code and the text stays in the log.
                LastFailureCode = startupState.ErrorMessage is null ? "STARTUP_IN_PROGRESS" : "STARTUP_FAILED",
                Uptime = ServerUptime.Elapsed.ToString(@"d\.hh\:mm\:ss"),
                Checks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["startup"] = startupState.ErrorMessage is null ? "starting" : "failed",
                },
            });
        }

        var detailed = healthCheckService.GetDetailedHealth();

        return Ok(new HealthResponse
        {
            Status = detailed.Status,
            Timestamp = DateTimeOffset.UtcNow,
            Version = detailed.Version,
            ActiveConnections = detailed.ActiveConnections,
            ActiveSessions = detailed.ActiveSessions,
            TotalDatabases = detailed.HostedDatabases,
            DatabasesOnline = detailed.DatabasesOnline,
            ErrorRatePercent = detailed.ErrorRatePercent,
            LastFailureCode = detailed.LastFailureCode,
            Uptime = ServerUptime.Elapsed.ToString(@"d\.hh\:mm\:ss"),
            Checks = detailed.Checks,
        });
    }

    /// <summary>
    /// Gets server metrics for monitoring dashboards.
    /// </summary>
    [HttpGet("metrics")]
    [Authorize(Roles = "admin,writer,reader")]
    [ProducesResponseType(typeof(MetricsResponse), 200)]
    public IActionResult GetMetrics()
    {
        var snapshot = metricsCollector.GetSnapshot();
        var memoryMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

        return Ok(new MetricsResponse
        {
            Timestamp = snapshot.Timestamp,
            ActiveConnections = snapshot.ActiveConnections,
            ActiveSessions = snapshot.ActiveSessions,
            TotalConnections = snapshot.Protocols.Values.Sum(static protocol => protocol.TotalConnections),
            TotalRequests = snapshot.TotalRequests,
            FailedRequests = snapshot.FailedRequests,
            ErrorRatePercent = snapshot.ErrorRatePercent,
            AverageLatencyMs = snapshot.AverageLatencyMs,
            QueriesPerSecond = snapshot.LastRequestAgeSeconds <= 1 && snapshot.TotalRequests > 0 ? 1 : 0,
            QueryRequests = snapshot.QueryRequests,
            NonQueryRequests = snapshot.NonQueryRequests,
            TotalRowsReturned = snapshot.TotalRowsReturned,
            TotalBytesReceived = snapshot.TotalBytesReceived,
            TotalBytesSent = snapshot.TotalBytesSent,
            LastFailureCode = snapshot.LastFailureCode,
            LastFailureTimestamp = snapshot.LastFailureTimestamp,
            MemoryUsageMb = Math.Round(memoryMb, 2),
            CpuUsagePercent = 0,
            ProtocolMetrics = snapshot.Protocols,
            DatabaseMetrics = databaseRegistry.DatabaseNames.ToDictionary(
                name => name,
                name => new DatabaseMetrics { Name = name, SizeMb = 0, ConnectionCount = 0 }),
        });
    }

    /// <summary>
    /// Takes a backup of a hosted database (issues #572, #612). <c>kind</c> selects full (default), differential or
    /// incremental, and <c>baseId</c> names the backup a delta is measured against — a differential needs a full
    /// backup, an incremental defaults to the newest backup. Administrator only: a backup copies the database to disk,
    /// which is an operator action.
    /// </summary>
    /// <param name="database">The hosted database name.</param>
    /// <param name="kind">The backup kind: <c>full</c> (default), <c>differential</c> or <c>incremental</c>.</param>
    /// <param name="baseId">For a delta, the backup it is based on.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created backup.</returns>
    /// <remarks>
    /// No <c>[ValidateAntiForgeryToken]</c>, by design: this API authenticates with the JWT bearer scheme only, which
    /// is now pinned on the action, so a request carrying the WebAdmin cookie cannot reach it and there is no ambient
    /// credential to forge (CSRF). The attribute cannot be used here either: it asks MVC for a filter this API-only
    /// pipeline never registers, so every call failed with <c>500</c> before reaching the action. CodeQL's
    /// <c>cs/web/missing-token-validation</c> flags the action anyway, because the project also hosts a cookie
    /// scheme for the admin UI.
    /// </remarks>
    [HttpPost("backup/start")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
    [ProducesResponseType(typeof(DatabaseBackupInfo), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> StartBackupAsync(
        [FromQuery] string database,
        [FromQuery] string? kind = null,
        [FromQuery] string? baseId = null,
        CancellationToken cancellationToken = default)
    {
        var safeDatabaseForLog = LogText.OneLine(database);

        if (string.IsNullOrWhiteSpace(database))
        {
            return BadRequest(new ErrorResponse { Error = "Database is required", Code = "INVALID_DATABASE", Details = "Pass ?database=<name>" });
        }

        if (databaseRegistry.GetDatabase(database) is null)
        {
            return BadRequest(new ErrorResponse { Error = "Database not found", Code = "DATABASE_NOT_FOUND", Details = $"Database '{database}' does not exist" });
        }

        var requestedKind = string.IsNullOrWhiteSpace(kind) ? DatabaseBackupService.FullKind : kind.Trim();

        try
        {
            // The service is stateless: its only dependency is the registry the controller already owns.
            var service = new DatabaseBackupService(databaseRegistry);
            DatabaseBackupInfo backup = requestedKind.ToLowerInvariant() switch
            {
                DatabaseBackupService.FullKind => await service.CreateAsync(database, cancellationToken).ConfigureAwait(false),
                DatabaseBackupService.DifferentialKind => string.IsNullOrWhiteSpace(baseId)
                    ? throw new ArgumentException("A differential backup requires ?baseId=<full backup id>.", nameof(baseId))
                    : await service.CreateDifferentialAsync(database, baseId, cancellationToken).ConfigureAwait(false),
                DatabaseBackupService.IncrementalKind => await service.CreateIncrementalAsync(database, baseId, cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown backup kind '{requestedKind}'. Use full, differential or incremental.", nameof(kind)),
            };

            return Ok(backup);
        }
        catch (ArgumentException ex)
        {
            // Caller error: an unknown kind, or a delta without the base it needs.
            return BadRequest(new ErrorResponse { Error = "Invalid backup request", Code = "INVALID_ARGUMENTS", Details = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // The base backup is not there (yet); nothing was written, so this is not a server fault.
            return BadRequest(new ErrorResponse { Error = "Backup cannot run", Code = "BACKUP_INVALID_STATE", Details = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Backup failed for '{Database}'", safeDatabaseForLog);
            return StatusCode(500, new ErrorResponse { Error = "Backup failed", Code = "BACKUP_ERROR", Details = ex.Message });
        }
    }

    /// <summary>
    /// Lists the backups on disk, newest first (issue #572). Administrator only.
    /// </summary>
    /// <param name="database">An optional database filter.</param>
    /// <returns>The backups that have a readable manifest.</returns>
    [HttpGet("backup/list")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(IReadOnlyList<DatabaseBackupInfo>), 200)]
    public IActionResult ListBackups([FromQuery] string? database = null) =>
        Ok(new DatabaseBackupService(databaseRegistry).List(database));

    /// <summary>
    /// Restores a full backup over a hosted database (issues #572, #612), reconstructing a delta chain first.
    /// Administrator only — it replaces the live database files.
    /// <para>
    /// No <c>[ValidateAntiForgeryToken]</c>: this API authenticates with the JWT bearer scheme only (there is no
    /// ambient cookie to forge), and the attribute asked MVC for a filter type this API-only pipeline never
    /// registers, so every call failed with <c>500</c> before reaching the action. The WebAdmin Razor pages keep
    /// their own <c>@Html.AntiForgeryToken()</c> protection.
    /// </para>
    /// </summary>
    /// <param name="database">The hosted database name.</param>
    /// <param name="backupId">The backup id (from backup/list).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What was restored.</returns>
    [HttpPost("backup/restore")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
    [ProducesResponseType(typeof(DatabaseRestoreInfo), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public async Task<IActionResult> RestoreBackupAsync(
        [FromQuery] string database,
        [FromQuery] string backupId,
        CancellationToken cancellationToken = default)
    {
        return await RunBackupActionAsync<DatabaseRestoreInfo>(
            database,
            backupId,
            "Restore",
            "RESTORE_REJECTED",
            "RESTORE_ERROR",
            (service, ct) => service.RestoreAsync(database, backupId, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared execution and error mapping for the backup restore/verify actions (audit #10): validates the
    /// database/backupId pair, runs the operation and maps a broken backup to <c>400 BACKUP_INTEGRITY</c>, a
    /// rejected state to <c>400</c> and anything else to <c>500</c> after logging.
    /// </summary>
    private async Task<IActionResult> RunBackupActionAsync<TResult>(
        string database,
        string backupId,
        string action,
        string rejectedCode,
        string errorCode,
        Func<DatabaseBackupService, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        var safeDatabaseForLog = LogText.OneLine(database);

        if (string.IsNullOrWhiteSpace(database) || string.IsNullOrWhiteSpace(backupId))
        {
            return BadRequest(new ErrorResponse { Error = "Database and backupId are required", Code = "INVALID_ARGUMENTS", Details = "Pass ?database=<name>&backupId=<id>" });
        }

        try
        {
            var result = await operation(new DatabaseBackupService(databaseRegistry), cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
        catch (BackupIntegrityException ex)
        {
            // Audit #10: the backup's stored payload no longer matches its manifest checksum (or its chain is broken).
            // The live database was not touched.
            return BadRequest(new ErrorResponse { Error = "Backup integrity check failed", Code = "BACKUP_INTEGRITY", Details = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // The database is not hosted, or the backup id is not one of its backups.
            return BadRequest(new ErrorResponse { Error = action + " rejected", Code = rejectedCode, Details = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Action} failed for '{Database}'", action, safeDatabaseForLog);
            return StatusCode(500, new ErrorResponse { Error = action + " failed", Code = errorCode, Details = ex.Message });
        }
    }

    /// <summary>
    /// Verifies a backup's integrity (audit #10, roadmap v2.4 "checksum + test-restore"): checks the stored
    /// payload's SHA-256 (and every link of a delta's chain) and, unless <paramref name="testRestore"/> is
    /// <see langword="false"/>, restores it into a temporary path and opens it read-only. Administrator only;
    /// never touches the live database.
    /// </summary>
    /// <param name="database">The hosted database name.</param>
    /// <param name="backupId">The backup id (from backup/list).</param>
    /// <param name="testRestore">Whether to also perform the temporary test restore (default true).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The verification facts.</returns>
    /// <remarks>
    /// GET, deliberately (audit #10): verification has no persistent effect — it hashes the stored backup and, at
    /// most, test-restores into a temporary path that is always deleted — so it is a safe read; a POST would trip
    /// CodeQL's <c>cs/web/missing-token-validation</c> because this API-only pipeline cannot run the MVC anti-forgery
    /// filter, while the endpoint authenticates with the JWT bearer scheme only.
    /// </remarks>
    [HttpGet("backup/verify")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin")]
    [ProducesResponseType(typeof(DatabaseBackupVerification), 200)]
    [ProducesResponseType(typeof(ErrorResponse), 400)]
    public Task<IActionResult> VerifyBackupAsync(
        [FromQuery] string database,
        [FromQuery] string backupId,
        [FromQuery] bool testRestore = true,
        CancellationToken cancellationToken = default) =>
        RunBackupActionAsync<DatabaseBackupVerification>(
            database,
            backupId,
            "Verify",
            "VERIFY_REJECTED",
            "VERIFY_ERROR",
            (service, ct) => service.VerifyAsync(database, backupId, testRestore, ct),
            cancellationToken);

    /// <summary>
    /// Gets what the server is executing right now — the queries in flight and the transaction conflicts — for the
    /// Operate view (issue #573). Administrator only: the payload names sessions, users and a SQL preview.
    /// </summary>
    /// <returns>The current activity snapshot.</returns>
    [HttpGet("management/activity")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(ManagementActivity), 200)]
    public IActionResult GetManagementActivity() =>
        Ok(ManagementActivityRegistry.Snapshot(sessionManager.ActiveSessionCount));

    /// <summary>
    /// Gets recent tenant access authorization audit events.
    /// </summary>
    [HttpGet("tenant-access/audit")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(TenantAccessAuditResponse), 200)]
    public IActionResult GetTenantAccessAudit(
        [FromQuery] int maxCount = 100,
        [FromQuery] bool deniedOnly = false)
    {
        var events = tenantAccessAuditStore.GetRecent(maxCount, deniedOnly);

        return Ok(new TenantAccessAuditResponse
        {
            TotalRetained = tenantAccessAuditStore.Count,
            Returned = events.Count,
            DeniedOnly = deniedOnly,
            Events = events.Select(static e => new TenantAccessAuditItem
            {
                TimestampUtc = e.TimestampUtc,
                IsAllowed = e.IsAllowed,
                Code = e.Code,
                Reason = e.Reason,
                Username = e.Username,
                TenantId = e.TenantId,
                Database = e.DatabaseName,
                Protocol = e.Protocol,
                Operation = e.Operation,
            }).ToArray(),
        });
    }

    /// <summary>
    /// Gets recent tenant security audit events.
    /// </summary>
    [HttpGet("tenant-security/audit")]
    [Authorize(Roles = "admin")]
    [ProducesResponseType(typeof(TenantSecurityAuditResponse), 200)]
    public IActionResult GetTenantSecurityAudit([FromQuery] int maxCount = 100)
    {
        var events = tenantSecurityAuditStore.GetRecent(maxCount);

        return Ok(new TenantSecurityAuditResponse
        {
            TotalRetained = tenantSecurityAuditStore.Count,
            Returned = events.Count,
            Events = events.Select(static e => new TenantSecurityAuditItem
            {
                TimestampUtc = e.TimestampUtc,
                EventType = e.EventType.ToString(),
                TenantId = e.TenantId,
                Database = e.DatabaseName,
                Principal = e.Principal,
                Protocol = e.Protocol,
                IsAllowed = e.IsAllowed,
                DecisionCode = e.DecisionCode,
                Reason = e.Reason,
            }).ToArray(),
        });
    }

    /// <summary>
    /// Classifies a statement for a log line without copying any of its text into the log.
    /// </summary>
    /// <param name="sql">Statement that failed, possibly <see langword="null"/>.</param>
    /// <returns>One of a fixed set of classes: <c>READ</c>, <c>WRITE</c>, <c>DDL</c>, <c>OTHER</c>, <c>EMPTY</c>.</returns>
    /// <remarks>
    /// Hardening: the previous log lines wrote the full statement, so a failed
    /// <c>INSERT INTO users VALUES ('secret')</c> put a literal credential into the server log and every aggregator
    /// behind it. The class is chosen from a fixed set of literals — never a substring of the statement — so a
    /// statement cannot forge a log entry, and the length is passed as a number.
    /// </remarks>
    private static string ClassifyStatement(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return "EMPTY";
        }

        var index = 0;
        while (index < sql.Length && (char.IsWhiteSpace(sql[index]) || sql[index] == '('))
        {
            index++;
        }

        var start = index;
        while (index < sql.Length && char.IsLetter(sql[index]))
        {
            index++;
        }

        return (index > start ? sql[start..index].ToUpperInvariant() : string.Empty) switch
        {
            "SELECT" or "WITH" or "EXPLAIN" or "SHOW" or "PRAGMA" => "READ",
            "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "UPSERT" or "REPLACE" => "WRITE",
            "CREATE" or "ALTER" or "DROP" or "TRUNCATE" or "RENAME" => "DDL",
            "" => "OTHER",
            _ => "OTHER",
        };
    }

    /// <summary>
    /// Resolves a database and creates a short-lived session for the REST request.
    /// </summary>
    private async Task<(DatabaseInstance? db, ClientSession? session, IActionResult? error)>
        ResolveSessionAsync(
        string? databaseName,
        DatabasePermission requiredPermission,
        CancellationToken cancellationToken)
    {
        var name = databaseName ?? "master";
        var db = databaseRegistry.GetDatabase(name);
        if (db is null)
        {
            var err = BadRequest(new ErrorResponse { Error = "Database not found", Code = "DATABASE_NOT_FOUND", Details = $"Database '{name}' does not exist" });
            return (null, null, err);
        }

        var decision = tenantAuthorizationPolicyService.AuthorizeDatabaseAccess(
            User,
            name,
            requiredPermission,
            protocol: "REST",
            operation: HttpContext.Request.Path);

        if (!decision.IsAllowed)
        {
            var err = Forbid();
            return (null, null, err);
        }

        // Enforce database grants at protocol level if available
        if (databaseAuthorizationService is not null)
        {
            var username = User.Identity?.Name;
            var tenantIdForGrants = User.GetTenantId() ?? authService.GetUserTenantId(username ?? string.Empty) ?? "default";

            if (!string.IsNullOrWhiteSpace(username))
            {
                var isGranted = await databaseAuthorizationService.AuthorizeOperationAsync(
                    tenantIdForGrants,
                    name,
                    username,
                    requiredPermission,
                    cancellationToken);

                if (!isGranted)
                {
                    logger.LogWarning(
                        "REST grants enforcement denied {Permission} for user '{User}' on database '{Database}' (protocol=REST, operation={Operation})",
                        requiredPermission,
                        LogText.OneLine(username),
                        LogText.OneLine(name),
                        LogText.OneLine(HttpContext.Request.Path));

                    var err = StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse
                        {
                            Error = "Database access denied",
                            Code = "DATABASE_GRANT_DENIED",
                            Details = $"Grant denied: {requiredPermission} on {name}",
                        });

                    return (null, null, err);
                }
            }
        }

        var role = RbacService.GetRoleFromPrincipal(User);
        var tenantId = User.GetTenantId() ?? authService.GetUserTenantId(User.Identity?.Name ?? string.Empty) ?? "default";
        SqlDialectKind? requestedDialect = null;
        string? dialectText = HttpContext.Request.Headers["X-SharpCoreDB-Dialect"].FirstOrDefault()
            ?? HttpContext.Request.Query["dialect"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(dialectText))
        {
            if (!SessionDialectSelection.TryParse(dialectText, out var parsedDialect))
            {
                return (null, null, BadRequest(new ErrorResponse
                {
                    Error = "Unknown SQL dialect",
                    Code = "INVALID_DIALECT",
                    Details = $"Unknown SQL dialect '{dialectText}'. Supported: Native, Sqlite, Postgres, TSql.",
                }));
            }

            requestedDialect = parsedDialect;
        }

        ClientSession session;
        try
        {
            session = await sessionManager.CreateSessionAsync(
                name,
                User.Identity?.Name ?? "anonymous",
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                role,
                tenantId,
                User,
                cancellationToken,
                dialect: requestedDialect);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex,
                "REST session creation denied by grants for user '{User}' on database '{Database}'",
                LogText.OneLine(User.Identity?.Name ?? "anonymous"),
                LogText.OneLine(name));

            var err = StatusCode(StatusCodes.Status403Forbidden,
                new ErrorResponse
                {
                    Error = "Database access denied",
                    Code = "DATABASE_GRANT_DENIED",
                    Details = ex.Message,
                });

            return (null, null, err);
        }

        return (db, session, null);
    }
}

// ── REST API Request/Response DTOs ──

/// <summary>Query request parameters.</summary>
public sealed record QueryRequest
{
    /// <summary>SQL query text.</summary>
    public required string Sql { get; init; }

    /// <summary>Query parameters.</summary>
    public Dictionary<string, object?>? Parameters { get; init; }

    /// <summary>Target database name (defaults to master).</summary>
    public string? Database { get; init; }

    /// <summary>Query timeout in milliseconds.</summary>
    public int? TimeoutMs { get; init; }
}

/// <summary>Query response data.</summary>
public sealed record QueryResponse
{
    /// <summary>Column information.</summary>
    public required ColumnInfo[] Columns { get; init; }

    /// <summary>Result rows.</summary>
    public required object?[][] Rows { get; init; }

    /// <summary>Number of rows returned.</summary>
    public required int RowsAffected { get; init; }

    /// <summary>Execution time in milliseconds.</summary>
    public required double ExecutionTimeMs { get; init; }
}

/// <summary>Column information.</summary>
public sealed record ColumnInfo
{
    /// <summary>Column name.</summary>
    public required string Name { get; init; }

    /// <summary>Column data type.</summary>
    public required string Type { get; init; }

    /// <summary>Whether column is nullable.</summary>
    public required bool Nullable { get; init; }

    /// <summary>Zero-based ordinal position in the table's column list.</summary>
    public int Ordinal { get; init; }

    /// <summary>Whether the column is part of the primary key.</summary>
    public bool IsPrimaryKey { get; init; }

    /// <summary>Whether the column has a single-column UNIQUE constraint.</summary>
    public bool IsUnique { get; init; }

    /// <summary>Whether the column is auto-generated.</summary>
    public bool IsAutoIncrement { get; init; }

    /// <summary>Declared literal default value, when the column has one that is not an expression (issue #574).</summary>
    public object? DefaultValue { get; init; }

    /// <summary>Declared default expression, e.g. <c>CURRENT_TIMESTAMP</c> (issue #574).</summary>
    public string? DefaultExpression { get; init; }

    /// <summary>Whether the column is a computed column (issue #874).</summary>
    public bool IsGenerated { get; init; }

    /// <summary>The computed column's expression, as declared (issue #874).</summary>
    public string? GenerationExpression { get; init; }

    /// <summary>The computed column's declared storage keyword, <c>STORED</c> or <c>VIRTUAL</c> (issue #874).</summary>
    public string? GeneratedStorage { get; init; }

    /// <summary>Whether the column is an identity column rather than a plain AUTOINCREMENT key (issue #874).</summary>
    public bool IsIdentity { get; init; }

    /// <summary>The identity generation, <c>ALWAYS</c> or <c>BY DEFAULT</c> (issue #874).</summary>
    public string? IdentityGeneration { get; init; }

    /// <summary>The identity start value (issue #874).</summary>
    public long? IdentityStart { get; init; }

    /// <summary>The identity increment (issue #874).</summary>
    public long? IdentityIncrement { get; init; }
}

/// <summary>Execute request parameters.</summary>
public sealed record ExecuteRequest
{
    /// <summary>SQL statement text.</summary>
    public required string Sql { get; init; }

    /// <summary>Statement parameters.</summary>
    public Dictionary<string, object?>? Parameters { get; init; }

    /// <summary>Target database name.</summary>
    public string? Database { get; init; }

    /// <summary>Execution timeout in milliseconds.</summary>
    public int? TimeoutMs { get; init; }
}

/// <summary>Execute response data.</summary>
public sealed record ExecuteResponse
{
    /// <summary>Number of rows affected.</summary>
    public required int RowsAffected { get; init; }

    /// <summary>Execution time in milliseconds.</summary>
    public required double ExecutionTimeMs { get; init; }
}

/// <summary>Batch request parameters.</summary>
public sealed record BatchRequest
{
    /// <summary>SQL statements to execute.</summary>
    public required string[] Statements { get; init; }

    /// <summary>Target database name.</summary>
    public string? Database { get; init; }

    /// <summary>Whether to execute in a transaction.</summary>
    public bool Transactional { get; init; }
}

/// <summary>Batch response data.</summary>
public sealed record BatchResponse
{
    /// <summary>Number of statements executed.</summary>
    public required int StatementsExecuted { get; init; }

    /// <summary>Total execution time in milliseconds.</summary>
    public required double TotalExecutionTimeMs { get; init; }

    /// <summary>Whether all statements succeeded.</summary>
    public required bool Success { get; init; }
}

/// <summary>Schema response data.</summary>
public sealed record SchemaResponse
{
    /// <summary>Database name.</summary>
    public required string Database { get; init; }

    /// <summary>Tables in the database.</summary>
    public required RestTableInfo[] Tables { get; init; }

    /// <summary>
    /// Every schema of the database: <c>public</c>, <c>information_schema</c>, <c>pg_catalog</c>, then the created
    /// ones and those a table name implies, by name (issue #874).
    /// </summary>
    public string[] Schemas { get; init; } = [];

    /// <summary>
    /// Stored procedures of the database, filled only when the request asked for them
    /// (<c>?includeProcedures=true</c>); otherwise an empty array (issue #658).
    /// </summary>
    public RestProcedureInfo[] Procedures { get; init; } = [];

    /// <summary>Last schema update timestamp.</summary>
    public required DateTimeOffset LastUpdated { get; init; }
}

/// <summary>Table information.</summary>
public sealed record RestTableInfo
{
    /// <summary>Table name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The table's schema: the prefix of <see cref="Name"/> (<c>sales</c> for <c>sales.orders</c>), or <c>public</c>
    /// for an unqualified name (issue #874).
    /// </summary>
    public string Schema { get; init; } = "public";

    /// <summary>Table columns.</summary>
    public required ColumnInfo[] Columns { get; init; }

    /// <summary>Number of rows in table.</summary>
    public long? RowCount { get; init; }

    /// <summary>Stable row locator for a table without a declared key, else null.</summary>
    public string? RowIdColumn { get; init; }

    /// <summary>Object type: <c>TABLE</c> or <c>VIEW</c> (issue #570).</summary>
    public string Type { get; init; } = "TABLE";

    /// <summary>Constraints with their foreign-key detail (issue #574).</summary>
    public RestConstraintInfo[] Constraints { get; init; } = [];

    /// <summary>
    /// A <c>CREATE TABLE</c> statement that recreates the table from metadata, when the request asked for it
    /// (<c>?includeScripts=true</c>); otherwise <c>null</c> (issue #574).
    /// </summary>
    public string? CreateTableScript { get; init; }
}

/// <summary>
/// A stored procedure as REST exposes it (issue #658): the definition the engine executes, with its declared
/// parameters, so a catalog never has to parse DDL.
/// </summary>
public sealed record RestProcedureInfo
{
    /// <summary>Procedure name.</summary>
    public required string Name { get; init; }

    /// <summary>The SQL body between <c>BEGIN</c> and <c>END</c>.</summary>
    public required string Body { get; init; }

    /// <summary>Declared parameters, in declaration order.</summary>
    public RestProcedureParameterInfo[] Parameters { get; init; } = [];
}

/// <summary>One declared parameter of a stored procedure (issue #658).</summary>
public sealed record RestProcedureParameterInfo
{
    /// <summary>Parameter name, including the leading <c>@</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Declared SQL type name.</summary>
    public required string TypeName { get; init; }

    /// <summary>Direction: <c>IN</c>, <c>OUT</c> or <c>INOUT</c>.</summary>
    public required string Mode { get; init; }
}

/// <summary>One constraint of a table, as REST exposes it (issue #574).</summary>
public sealed record RestConstraintInfo
{
    /// <summary>Deterministic constraint name, e.g. <c>PRIMARY_KEY:orders</c>.</summary>
    public required string Name { get; init; }

    /// <summary>SQL constraint type: <c>PRIMARY KEY</c>, <c>UNIQUE</c>, <c>FOREIGN KEY</c>, <c>CHECK</c> or <c>NOT NULL</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Columns the constraint covers.</summary>
    public required string[] Columns { get; init; }

    /// <summary>CHECK expression, when the constraint is a CHECK.</summary>
    public string? Expression { get; init; }

    /// <summary>Referenced table, when the constraint is a foreign key.</summary>
    public string? ReferencedTable { get; init; }

    /// <summary>Referenced columns, when the constraint is a foreign key.</summary>
    public string[] ReferencedColumns { get; init; } = [];

    /// <summary>Name of the referenced key's constraint, when the referenced table declares one.</summary>
    public string? ReferencedConstraint { get; init; }

    /// <summary>ON UPDATE action in SQL spelling.</summary>
    public string OnUpdate { get; init; } = "NO ACTION";

    /// <summary>ON DELETE action in SQL spelling.</summary>
    public string OnDelete { get; init; } = "NO ACTION";
}

/// <summary>Database list response.</summary>
public sealed record DatabaseListResponse
{
    /// <summary>All hosted databases.</summary>
    public required DatabaseInfo[] Databases { get; init; }
}

/// <summary>Database information.</summary>
public sealed record DatabaseInfo
{
    /// <summary>Database name.</summary>
    public required string Name { get; init; }

    /// <summary>Whether this is a system database.</summary>
    public required bool IsSystemDatabase { get; init; }

    /// <summary>Whether this database is read-only.</summary>
    public required bool IsReadOnly { get; init; }
}

/// <summary>Health response data.</summary>
public sealed record HealthResponse
{
    /// <summary>Health status.</summary>
    public required string Status { get; init; }

    /// <summary>Response timestamp.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>Server version.</summary>
    public required string Version { get; init; }

    /// <summary>Active connections.</summary>
    public required int ActiveConnections { get; init; }

    /// <summary>Active sessions.</summary>
    public required int ActiveSessions { get; init; }

    /// <summary>Total databases.</summary>
    public required int TotalDatabases { get; init; }

    /// <summary>Databases currently online.</summary>
    public required int DatabasesOnline { get; init; }

    /// <summary>Current failed request percentage.</summary>
    public required double ErrorRatePercent { get; init; }

    /// <summary>Most recent error code observed in metrics.</summary>
    public required string LastFailureCode { get; init; }

    /// <summary>Server uptime (d.hh:mm:ss).</summary>
    public required string Uptime { get; init; }

    /// <summary>Named health checks for quick triage.</summary>
    public required Dictionary<string, string> Checks { get; init; }
}

/// <summary>Metrics response data.</summary>
public sealed record MetricsResponse
{
    /// <summary>Response timestamp.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>Queries per second.</summary>
    public required double QueriesPerSecond { get; init; }

    /// <summary>Active connections.</summary>
    public required int ActiveConnections { get; init; }

    /// <summary>Active sessions.</summary>
    public required int ActiveSessions { get; init; }

    /// <summary>Total connections since startup.</summary>
    public required long TotalConnections { get; init; }

    /// <summary>Total requests since startup.</summary>
    public required long TotalRequests { get; init; }

    /// <summary>Total failed requests since startup.</summary>
    public required long FailedRequests { get; init; }

    /// <summary>Current failed request percentage.</summary>
    public required double ErrorRatePercent { get; init; }

    /// <summary>Average request latency in milliseconds.</summary>
    public required double AverageLatencyMs { get; init; }

    /// <summary>Total query-style requests.</summary>
    public required long QueryRequests { get; init; }

    /// <summary>Total non-query requests.</summary>
    public required long NonQueryRequests { get; init; }

    /// <summary>Total rows returned by query operations.</summary>
    public required long TotalRowsReturned { get; init; }

    /// <summary>Total network payload bytes received.</summary>
    public required long TotalBytesReceived { get; init; }

    /// <summary>Total network payload bytes sent.</summary>
    public required long TotalBytesSent { get; init; }

    /// <summary>Most recent failure code.</summary>
    public required string LastFailureCode { get; init; }

    /// <summary>Timestamp of the most recent failure.</summary>
    public required DateTimeOffset? LastFailureTimestamp { get; init; }

    /// <summary>Memory usage in MB.</summary>
    public required double MemoryUsageMb { get; init; }

    /// <summary>CPU usage percentage.</summary>
    public required double CpuUsagePercent { get; init; }

    /// <summary>Per-protocol counters for requests, errors, and messages.</summary>
    public required Dictionary<string, ProtocolMetricsSnapshot> ProtocolMetrics { get; init; }

    /// <summary>Per-database metrics.</summary>
    public required Dictionary<string, DatabaseMetrics> DatabaseMetrics { get; init; }
}

/// <summary>Database metrics.</summary>
public sealed record DatabaseMetrics
{
    /// <summary>Database name.</summary>
    public required string Name { get; init; }

    /// <summary>Database size in MB.</summary>
    public required double SizeMb { get; init; }

    /// <summary>Active connections to this database.</summary>
    public required int ConnectionCount { get; init; }
}

/// <summary>Error response data.</summary>
public sealed record ErrorResponse
{
    /// <summary>Error message.</summary>
    public required string Error { get; init; }

    /// <summary>Error code.</summary>
    public required string Code { get; init; }

    /// <summary>Additional error details.</summary>
    public string? Details { get; init; }
}

/// <summary>Login request parameters.</summary>
public sealed record LoginRequest
{
    /// <summary>Username.</summary>
    public required string Username { get; init; }

    /// <summary>Plaintext password.</summary>
    public required string Password { get; init; }
}

/// <summary>Login response with JWT token.</summary>
public sealed record LoginResponse
{
    /// <summary>JWT bearer token.</summary>
    public required string Token { get; init; }

    /// <summary>Assigned role (admin, writer, reader).</summary>
    public required string Role { get; init; }

    /// <summary>Token expiration timestamp.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Tenant access audit response payload.</summary>
public sealed record TenantAccessAuditResponse
{
    /// <summary>Total retained audit events in memory.</summary>
    public required int TotalRetained { get; init; }

    /// <summary>Number of returned events.</summary>
    public required int Returned { get; init; }

    /// <summary>Whether response is denied-only filtered.</summary>
    public required bool DeniedOnly { get; init; }

    /// <summary>Returned audit events.</summary>
    public required TenantAccessAuditItem[] Events { get; init; }
}

/// <summary>Single tenant access audit item.</summary>
public sealed record TenantAccessAuditItem
{
    /// <summary>Event timestamp in UTC.</summary>
    public required DateTime TimestampUtc { get; init; }

    /// <summary>Authorization decision.</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>Decision code.</summary>
    public required string Code { get; init; }

    /// <summary>Decision reason.</summary>
    public required string Reason { get; init; }

    /// <summary>User name for the request.</summary>
    public required string Username { get; init; }

    /// <summary>Tenant identifier.</summary>
    public required string TenantId { get; init; }

    /// <summary>Database name.</summary>
    public required string Database { get; init; }

    /// <summary>Protocol name.</summary>
    public required string Protocol { get; init; }

    /// <summary>Operation identifier.</summary>
    public required string Operation { get; init; }
}

/// <summary>Tenant security audit response payload.</summary>
public sealed record TenantSecurityAuditResponse
{
    /// <summary>Total retained audit events in memory.</summary>
    public required int TotalRetained { get; init; }

    /// <summary>Number of returned events.</summary>
    public required int Returned { get; init; }

    /// <summary>Returned security audit events.</summary>
    public required TenantSecurityAuditItem[] Events { get; init; }
}

/// <summary>Single tenant security audit item.</summary>
public sealed record TenantSecurityAuditItem
{
    /// <summary>Event timestamp in UTC.</summary>
    public required DateTime TimestampUtc { get; init; }

    /// <summary>Security event type.</summary>
    public required string EventType { get; init; }

    /// <summary>Tenant identifier.</summary>
    public required string TenantId { get; init; }

    /// <summary>Database name.</summary>
    public required string Database { get; init; }

    /// <summary>Principal identifier.</summary>
    public required string Principal { get; init; }

    /// <summary>Protocol.</summary>
    public required string Protocol { get; init; }

    /// <summary>Authorization decision.</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>Decision code.</summary>
    public required string DecisionCode { get; init; }

    /// <summary>Decision reason.</summary>
    public required string Reason { get; init; }
}

