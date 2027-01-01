// <copyright file="RbacService.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Claims;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>
/// Role-Based Access Control service.
/// Maps roles to permissions and enforces authorization for gRPC methods and REST endpoints.
/// C# 15: Primary constructor, collection expressions, pattern matching.
/// </summary>
public sealed class RbacService(ILogger<RbacService> logger)
{
    private readonly ILogger<RbacService> _logger = logger;

    /// <summary>
    /// Maps gRPC method names to the minimum permission required.
    /// Public methods (HealthCheck, Connect) are not listed — they bypass RBAC.
    /// <para>
    /// Keys are in the normalized <c>Service/Method</c> form produced by <see cref="GrpcMethodName.Normalize"/>,
    /// not the wire form: the proto's package is <c>sharpcoredb.v1</c>, so callers see
    /// <c>/sharpcoredb.v1.DatabaseService/ExecuteNonQuery</c>. Keying on the version-less <c>Service/Method</c>
    /// shape is what keeps an entry matching after a package bump.
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, Permission> GrpcMethodPermissions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DatabaseService/Ping"] = Permission.Read,
        ["DatabaseService/ExecuteQuery"] = Permission.Read,
        ["DatabaseService/ExecuteNonQuery"] = Permission.Write,
        ["DatabaseService/ExecuteBatch"] = Permission.Batch,
        ["DatabaseService/Subscribe"] = Permission.Read,
        ["DatabaseService/SubscribeChanges"] = Permission.Read,
        ["DatabaseService/Unsubscribe"] = Permission.Read,
        ["DatabaseService/BeginTransaction"] = Permission.Transaction,
        ["DatabaseService/CommitTransaction"] = Permission.Transaction,
        ["DatabaseService/RollbackTransaction"] = Permission.Transaction,
        ["DatabaseService/VectorSearch"] = Permission.VectorSearch,
        ["DatabaseService/Disconnect"] = Permission.Read,
        // Issue #573: the live activity snapshot names sessions, users and a SQL preview, so gRPC mirrors the
        // administrator-only REST endpoint rather than the reader-level metrics permission.
        ["DatabaseService/GetActivity"] = Permission.ViewDiagnostics,
        ["DatabaseService/Explain"] = Permission.SchemaRead,
        // Issue #576: the audit payload names principals and databases, so it mirrors the admin-only REST endpoint.
        ["DatabaseService/GetSecurityAudit"] = Permission.ViewDiagnostics,
        // Issue #572: backups copy the whole database and restore replaces its files — administrator only, like REST.
        ["DatabaseService/StartBackup"] = Permission.CreateDatabase,
        ["DatabaseService/ListBackups"] = Permission.ViewDiagnostics,
        ["DatabaseService/RestoreBackup"] = Permission.CreateDatabase,
    };

    /// <summary>
    /// Maps REST endpoints (METHOD path) to the minimum permission required.
    /// </summary>
    private static readonly Dictionary<string, Permission> RestEndpointPermissions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["POST /api/v1/query"] = Permission.Read,
        ["POST /api/v1/execute"] = Permission.Write,
        ["POST /api/v1/batch"] = Permission.Batch,
        ["GET /api/v1/schema"] = Permission.SchemaRead,
        ["GET /api/v1/databases"] = Permission.SchemaRead,
        ["GET /api/v1/metrics"] = Permission.ViewMetrics,
    };

    /// <summary>
    /// Returns the combined permissions granted by a <see cref="DatabaseRole"/>.
    /// </summary>
    /// <param name="role">The role to resolve.</param>
    /// <returns>Composite permission flags.</returns>
    public static Permission GetPermissionsForRole(DatabaseRole role) => role switch
    {
        DatabaseRole.Reader => Permission.AllReader,
        DatabaseRole.Writer => Permission.AllWriter,
        DatabaseRole.Admin => Permission.AllAdmin,
        _ => Permission.None,
    };

    /// <summary>
    /// Extracts the highest <see cref="DatabaseRole"/> from a <see cref="ClaimsPrincipal"/>.
    /// Falls back to <see cref="DatabaseRole.Reader"/> when no role claim is present.
    /// </summary>
    /// <param name="principal">The authenticated principal.</param>
    /// <returns>The effective role.</returns>
    public static DatabaseRole GetRoleFromPrincipal(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var roleClaims = principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();

        if (roleClaims.Count == 0)
        {
            return DatabaseRole.Reader;
        }

        // Return the highest role found
        if (roleClaims.Any(r => r.Equals("admin", StringComparison.OrdinalIgnoreCase)))
        {
            return DatabaseRole.Admin;
        }

        if (roleClaims.Any(r => r.Equals("writer", StringComparison.OrdinalIgnoreCase)))
        {
            return DatabaseRole.Writer;
        }

        return DatabaseRole.Reader;
    }

    /// <summary>
    /// Checks whether a role has the required permission.
    /// </summary>
    /// <param name="role">The user's role.</param>
    /// <param name="required">The permission to check.</param>
    /// <returns>True when permission is granted.</returns>
    public static bool HasPermission(DatabaseRole role, Permission required)
    {
        var granted = GetPermissionsForRole(role);
        return (granted & required) == required;
    }

    /// <summary>
    /// Resolves the required <see cref="Permission"/> for a gRPC method.
    /// Returns <c>null</c> when the method is public (no permission needed).
    /// </summary>
    /// <param name="grpcMethod">
    /// gRPC method name in any form — the wire form (<c>/sharpcoredb.v1.DatabaseService/ExecuteQuery</c>)
    /// and the shorter <c>sharpcoredb.DatabaseService/ExecuteQuery</c> both resolve.
    /// </param>
    /// <returns>Required permission or null for public methods.</returns>
    public static Permission? GetRequiredPermissionForGrpcMethod(string grpcMethod)
    {
        ArgumentNullException.ThrowIfNull(grpcMethod);
        return GrpcMethodPermissions.GetValueOrDefault(GrpcMethodName.Normalize(grpcMethod));
    }

    /// <summary>
    /// Resolves the required <see cref="Permission"/> for a REST endpoint.
    /// </summary>
    /// <param name="method">HTTP method (GET, POST, etc.).</param>
    /// <param name="path">Request path (e.g. "/api/v1/query").</param>
    /// <returns>Required permission or null when endpoint is public.</returns>
    public static Permission? GetRequiredPermissionForRestEndpoint(string method, string path)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        var key = $"{method.ToUpperInvariant()} {path}";
        return RestEndpointPermissions.GetValueOrDefault(key);
    }

    /// <summary>
    /// Authorizes a gRPC call. Logs and returns false when denied.
    /// </summary>
    /// <param name="principal">Authenticated principal.</param>
    /// <param name="grpcMethod">Full gRPC method name.</param>
    /// <returns>True when authorized.</returns>
    public bool AuthorizeGrpcCall(ClaimsPrincipal principal, string grpcMethod)
    {
        var required = GetRequiredPermissionForGrpcMethod(grpcMethod);
        if (required is null)
        {
            // Public method — always allowed
            return true;
        }

        var role = GetRoleFromPrincipal(principal);
        var authorized = HasPermission(role, required.Value);

        if (!authorized)
        {
            var username = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "unknown";
            _logger.LogWarning(
                "RBAC denied: user '{Username}' (role={Role}) lacks permission {Permission} for {Method}",
                username, role, required.Value, grpcMethod);
        }

        return authorized;
    }

    /// <summary>
    /// Authorizes a REST request. Logs and returns false when denied.
    /// </summary>
    /// <param name="principal">Authenticated principal.</param>
    /// <param name="httpMethod">HTTP method.</param>
    /// <param name="path">Request path.</param>
    /// <returns>True when authorized.</returns>
    public bool AuthorizeRestRequest(ClaimsPrincipal principal, string httpMethod, string path)
    {
        var required = GetRequiredPermissionForRestEndpoint(httpMethod, path);
        if (required is null)
        {
            return true;
        }

        var role = GetRoleFromPrincipal(principal);
        var authorized = HasPermission(role, required.Value);

        if (!authorized)
        {
            var username = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "unknown";
            _logger.LogWarning(
                "RBAC denied: user '{Username}' (role={Role}) lacks permission {Permission} for {HttpMethod} {Path}",
                username, role, required.Value, httpMethod, path);
        }

        return authorized;
    }
}
