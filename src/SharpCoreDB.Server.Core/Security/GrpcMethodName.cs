// <copyright file="GrpcMethodName.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core.Security;

/// <summary>
/// The single resolver for gRPC method identifiers on the server.
/// <para>
/// A gRPC call carries <c>/package.Service/Method</c>, and this server's proto declares
/// <c>package sharpcoredb.v1;</c>, so <c>ServerCallContext.Method</c> is
/// <c>/sharpcoredb.v1.DatabaseService/Connect</c>. The authorization interceptor and the RBAC map used
/// to compare that against <c>sharpcoredb.DatabaseService/Connect</c> (no <c>.v1</c>), which never
/// matched — every method fell through as "unknown" (public) and <c>Connect</c>/<c>HealthCheck</c> were
/// rejected before the handler could authenticate. Both now resolve names through this type, so there
/// is one definition of "which method is this" and a future proto package rename (<c>v1</c> → <c>v2</c>)
/// cannot silently switch authorization off again.
/// </para>
/// </summary>
public static class GrpcMethodName
{
    /// <summary>
    /// Normalizes a gRPC method to <c>Service/Method</c>, dropping the leading slash, the package and
    /// the package version.
    /// </summary>
    /// <param name="grpcMethod">
    /// Full gRPC method name — <c>/sharpcoredb.v1.DatabaseService/Connect</c>,
    /// <c>sharpcoredb.DatabaseService/Connect</c> or the already-normalized <c>DatabaseService/Connect</c>.
    /// </param>
    /// <returns>The normalized <c>Service/Method</c> name, or the input trimmed when it is not a gRPC path.</returns>
    public static string Normalize(string grpcMethod)
    {
        ArgumentNullException.ThrowIfNull(grpcMethod);

        var trimmed = grpcMethod.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return trimmed;
        }

        var service = segments[^2];
        var method = segments[^1];

        var lastDot = service.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < service.Length - 1)
        {
            service = service[(lastDot + 1)..];
        }

        return $"{service}/{method}";
    }
}
