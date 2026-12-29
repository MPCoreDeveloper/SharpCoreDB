// <copyright file="PgWireStatementAuthorizer.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core.Observability;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>The result of authorizing one PostgreSQL-wire statement.</summary>
internal sealed record PgWireAuthorizationDecision(
    bool IsAllowed,
    string ErrorCode,
    string Reason,
    string Operation)
{
    public static PgWireAuthorizationDecision Allow(string operation) => new(true, string.Empty, string.Empty, operation);

    public static PgWireAuthorizationDecision Deny(string operation, string reason) => new(false, "42501", reason, operation);
}

/// <summary>
/// Applies the configured role, authenticated tenant/database scope, and opt-in database grants to one classified
/// PostgreSQL-wire statement. Every check fails closed, and a denial carries SQLSTATE 42501.
/// </summary>
internal sealed class PgWireStatementAuthorizer(
    TenantAuthorizationPolicyService tenantAuthorizationPolicyService,
    DatabaseAuthorizationService? databaseAuthorizationService,
    ILogger logger)
{
    private readonly TenantAuthorizationPolicyService _tenantAuthorizationPolicyService = tenantAuthorizationPolicyService;
    private readonly DatabaseAuthorizationService? _databaseAuthorizationService = databaseAuthorizationService;
    private readonly ILogger _logger = logger;

    public async Task<PgWireAuthorizationDecision> AuthorizeAsync(
        ClientSession session,
        PgWireStatementClassification classification,
        string operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(classification);

        var databaseName = session.DatabaseInstance.Configuration.Name;
        if (classification.RequiresAdminRole && session.Role != DatabaseRole.Admin)
        {
            return Deny(
                session,
                databaseName,
                operation,
                classification,
                "required admin role");
        }

        if (!RbacService.HasPermission(session.Role, classification.RequiredRolePermission))
        {
            return Deny(
                session,
                databaseName,
                operation,
                classification,
                $"{session.Role} role lacks {classification.RequiredRolePermission}");
        }

        var principal = session.Principal;
        if (principal is null)
        {
            return Deny(
                session,
                databaseName,
                operation,
                classification,
                "authenticated principal missing");
        }

        var tenantDecision = _tenantAuthorizationPolicyService.AuthorizeDatabaseAccess(
            principal,
            databaseName,
            classification.RequiredDatabasePermission,
            protocol: "Binary",
            operation: $"{operation}:{classification.Operation}");

        if (!tenantDecision.IsAllowed)
        {
            return Deny(
                session,
                databaseName,
                operation,
                classification,
                tenantDecision.Code);
        }

        if (_databaseAuthorizationService is not null &&
            !string.IsNullOrWhiteSpace(session.UserName))
        {
            var granted = await _databaseAuthorizationService.AuthorizeSessionOperationAsync(
                session.TenantId,
                databaseName,
                session.UserName,
                classification.RequiredDatabasePermission,
                cancellationToken).ConfigureAwait(false);

            if (!granted)
            {
                return Deny(
                    session,
                    databaseName,
                    operation,
                    classification,
                    "database grant does not allow the operation");
            }
        }

        return PgWireAuthorizationDecision.Allow(classification.Operation);
    }

    private PgWireAuthorizationDecision Deny(
        ClientSession session,
        string databaseName,
        string operation,
        PgWireStatementClassification classification,
        string reason)
    {
        _logger.LogWarning(
            "PostgreSQL wire authorization denied: user={User} tenant={Tenant} database={Database} protocol=Binary operation={Operation} statement={Statement} requiredRole={RolePermission} requiredDatabase={DatabasePermission} reason={Reason}",
            LogText.OneLine(session.UserName ?? "anonymous"),
            LogText.OneLine(session.TenantId),
            LogText.OneLine(databaseName),
            LogText.OneLine(operation),
            LogText.OneLine(classification.Operation),
            classification.RequiredRolePermission,
            classification.RequiredDatabasePermission,
            LogText.OneLine(reason));

        return PgWireAuthorizationDecision.Deny(classification.Operation, reason);
    }
}
