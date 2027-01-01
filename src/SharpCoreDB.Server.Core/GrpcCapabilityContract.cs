// <copyright file="GrpcCapabilityContract.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// One RPC of <c>DatabaseService</c>, with the state this build answers it in (issue #575: a client could not tell
/// which declared RPC actually works, and the server advertised <c>Analytics</c> and <c>Graph</c> while
/// <c>ExecuteAnalytics</c>, <c>GraphTraverse</c> and <c>GraphShortestPath</c> answered <c>UNIMPLEMENTED</c>).
/// </summary>
/// <param name="Name">The RPC name, exactly as the proto declares it.</param>
/// <param name="Implemented">Whether this build answers it with anything other than <c>UNIMPLEMENTED</c>.</param>
/// <param name="Note">How a client reaches the capability when the RPC itself is not implemented.</param>
public sealed record RpcCapability(string Name, bool Implemented, string Note = "");

/// <summary>
/// One optional package, with an honest statement of where it is callable (issue #575: SCDMS wants to advertise
/// remote parity per studio, and a capability contract — ADR-0004 in that repository — is the input for it).
/// </summary>
/// <param name="Package">The package/surface name.</param>
/// <param name="OverGrpc">How it is reachable over the network today; <c>local-only</c> when it is not.</param>
/// <param name="OverSql">How it is reachable through SQL, when it is.</param>
/// <param name="Note">The caveat a UI has to show.</param>
public sealed record PackageCapability(string Package, string OverGrpc, string OverSql, string Note);

/// <summary>
/// The server's capability contract: the single source of truth for what <c>DatabaseService</c> actually answers,
/// what it advertises in <c>ConnectResponse.supported_features</c> / <c>ServerInfoResponse.supported_features</c>, and
/// which optional package is callable over gRPC or only locally.
/// <para>
/// It exists so the advertised feature list cannot claim more than the service delivers: before this, the list was
/// hardcoded in two places and named <c>Analytics</c> and <c>Graph</c>, whose RPCs answer <c>UNIMPLEMENTED</c>.
/// </para>
/// <para>
/// Pinned by <c>GrpcCapabilityContractTests</c>, which reflects over <c>DatabaseServiceBase</c> (a new proto RPC fails
/// the test until it is listed here) and then invokes every RPC to assert the state recorded for it.
/// Documented for consumers in <c>docs/server/GRPC_CAPABILITY_MATRIX.md</c>.
/// </para>
/// </summary>
public static class GrpcCapabilityContract
{
    /// <summary>The <c>OverGrpc</c> value that marks a package as not reachable over the network.</summary>
    private const string LocalOnly = "local-only";

    /// <summary>Every RPC the service declares, with its state.</summary>
    public static IReadOnlyList<RpcCapability> Rpcs { get; } =
    [
        new("Connect", true),
        new("Disconnect", true),
        new("Ping", true),
        new("ExecuteQuery", true),
        new("ExecuteNonQuery", true),
        new("ExecuteBatch", false, "Send the statements as separate ExecuteNonQuery calls, or one script through ExecuteNonQuery."),
        new("PrepareStatement", false, "Send parameterised SQL through ExecuteQuery/ExecuteNonQuery; the embedded engine prepares internally."),
        new("ExecutePrepared", false, "Send the parameterised statement again through ExecuteQuery."),
        new("ClosePrepared", false, "Nothing to close: no server-side prepared handle is created."),
        new("BeginTransaction", true),
        new("CommitTransaction", true),
        new("RollbackTransaction", true),
        new("VectorSearch", true),
        new("VectorSearchBatch", false, "Issue one VectorSearch per query."),
        new("GetSchema", true),
        new("CreateTable", false, "Execute the CREATE TABLE statement through ExecuteNonQuery."),
        new("AlterTable", false, "Execute the ALTER TABLE statement through ExecuteNonQuery."),
        new("DropTable", false, "Execute the DROP TABLE statement through ExecuteNonQuery."),
        new("CreateIndex", false, "Execute the CREATE INDEX statement through ExecuteNonQuery."),
        new("DropIndex", false, "Execute the DROP INDEX statement through ExecuteNonQuery."),
        new("GraphTraverse", false, "Local-only: the SharpCoreDB.Graph package is not reachable over gRPC yet."),
        new("GraphShortestPath", false, "Local-only: the SharpCoreDB.Graph package is not reachable over gRPC yet."),
        new("ExecuteAnalytics", false, "Analytics run through SQL: SELECT with the aggregate/window functions (AVG, STDDEV, PERCENTILE, ROW_NUMBER, ...)."),
        new("HealthCheck", true),
        new("GetServerInfo", true),
        new("GetMetrics", true),
        new("GetActivity", true),
        new("Explain", true),
        new("GetSecurityAudit", true),
        new("StartBackup", true),
        new("ListBackups", true),
        new("RestoreBackup", true),
        new("VerifyBackup", true),
        new("Subscribe", true, "Optional change notification stream; requires Notifications:Enabled=true."),
        new("SubscribeChanges", true, "Alias for Subscribe; requires Notifications:Enabled=true."),
        new("Unsubscribe", true, "Ends a subscription owned by the session."),
    ];

    /// <summary>The RPC names this build answers <c>UNIMPLEMENTED</c>.</summary>
    public static IReadOnlyList<string> UnimplementedRpcs { get; } =
        [.. Rpcs.Where(static rpc => !rpc.Implemented).Select(static rpc => rpc.Name)];

    /// <summary>
    /// The optional packages a studio lists, and where each one is callable. <c>OverGrpc</c> is not a promise: it is
    /// what this build answers, so a UI can label a studio "remote" or "local only" truthfully.
    /// </summary>
    public static IReadOnlyList<PackageCapability> Packages { get; } =
    [
        new("SharpCoreDB.Analytics", LocalOnly, "SQL aggregates/window functions",
            "ExecuteAnalytics answers UNIMPLEMENTED; the SQL surface covers the same functions."),
        new("SharpCoreDB.VectorSearch", "VectorSearch RPC", "CREATE VECTOR INDEX + SQL",
            "Single searches only: VectorSearchBatch answers UNIMPLEMENTED."),
        new("SharpCoreDB.Graph", LocalOnly, "Graph tables are SELECT-able",
            "GraphTraverse and GraphShortestPath answer UNIMPLEMENTED."),
        new("SharpCoreDB.Graph.Advanced", LocalOnly, "Graph tables are SELECT-able",
            "No network surface; community detection and centrality run in-process."),
        new("SharpCoreDB.Search", LocalOnly, "Full-text SQL (MATCH / full-text index)",
            "No dedicated RPC; the lexical leg is reachable through SQL."),
        new("SharpCoreDB.HybridSearch", LocalOnly, "VectorSearch RPC for the vector leg",
            "Fusion/routing options are not exposed over gRPC."),
        new("Time-series", LocalOnly, "SQL (the time-series tables are ordinary tables)",
            "Archival/tiering controls are in-process only."),
    ];

    /// <summary>
    /// The features this build actually delivers over gRPC, advertised in <c>ConnectResponse.supported_features</c>
    /// and <c>ServerInfoResponse.supported_features</c>. Deliberately shorter than the proto: an entry here is a
    /// promise that the matching RPC answers.
    /// </summary>
    public static IReadOnlyList<string> SupportedFeatures { get; } =
        ["SQL", "Transactions", "VectorSearch", "Schema", "Monitoring", "RBAC"];
}
