// <copyright file="GrpcCapabilityContractTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Observability;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;
using SharpCoreDB.Server.Protocol;
using SharpCoreDB.Services;
using Xunit;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #575: it was not confirmed or documented which RPCs a network client can actually call, and the server
/// advertised <c>Analytics</c> and <c>Graph</c> in <c>supported_features</c> while <c>ExecuteAnalytics</c>,
/// <c>GraphTraverse</c> and <c>GraphShortestPath</c> answered <c>UNIMPLEMENTED</c>.
/// <para>
/// These cases pin the capability contract two ways: the contract must list every RPC the proto declares (so a new
/// RPC cannot be added without a decision), and every RPC must behave the way the contract says it does — the
/// documented-<c>UNIMPLEMENTED</c> ones answer <c>UNIMPLEMENTED</c>, the rest do not.
/// </para>
/// </summary>
public sealed class GrpcCapabilityContractTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void Contract_ListsEveryRpcTheProtoDeclares()
    {
        var declared = typeof(SharpCoreDB.Server.Protocol.DatabaseService.DatabaseServiceBase)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Select(method => method.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var listed = GrpcCapabilityContract.Rpcs
            .Select(rpc => rpc.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(declared, listed);
        Assert.Equal(listed.Length, GrpcCapabilityContract.Rpcs.Select(rpc => rpc.Name).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Contract_AdvertisesOnlyFeaturesWhoseRpcsAnswer()
    {
        // Analytics and Graph used to be advertised although their RPCs answer UNIMPLEMENTED.
        Assert.DoesNotContain("Analytics", GrpcCapabilityContract.SupportedFeatures);
        Assert.DoesNotContain("Graph", GrpcCapabilityContract.SupportedFeatures);
        Assert.Contains("VectorSearch", GrpcCapabilityContract.SupportedFeatures);
        Assert.Contains("SQL", GrpcCapabilityContract.SupportedFeatures);
    }

    [Fact]
    public async Task EveryRpc_BehavesAsTheContractSays()
    {
        var invocations = Invocations();
        var listed = GrpcCapabilityContract.Rpcs.Select(rpc => rpc.Name).ToArray();

        Assert.Equal(
            listed.OrderBy(name => name, StringComparer.Ordinal),
            invocations.Keys.OrderBy(name => name, StringComparer.Ordinal));

        foreach (var rpc in GrpcCapabilityContract.Rpcs)
        {
            var exception = await Record.ExceptionAsync(invocations[rpc.Name]);
            var unimplemented = exception is RpcException { StatusCode: StatusCode.Unimplemented };

            Assert.Equal(!rpc.Implemented, unimplemented);
        }
    }

    [Fact]
    public async Task GetActivity_ReturnsTheLiveSnapshot()
    {
        using (ManagementActivityRegistry.Begin("session-activity", "testdb", "admin", "SELECT 1"))
        {
            var response = await _service.GetActivity(new GetActivityRequest(), TestServerCallContext.Create());

            Assert.True(response.ActiveSessionCount >= 0);
            Assert.Contains(
                response.ActiveQueries,
                query => query.SessionId == "session-activity" && query.Database == "testdb");
        }
    }

    [Fact]
    public async Task Explain_ReturnsTheVersionedPlanModel()
    {
        const string sql = "SELECT * FROM items WHERE id = 1 ORDER BY id LIMIT 5";
        var response = await _service.Explain(new ExplainRequest { Sql = sql }, TestServerCallContext.Create());

        Assert.Equal(QueryPlanExplainer.CurrentVersion, response.Version);
        Assert.Equal("json", response.Format);
        Assert.Equal(QueryPlanExplainer.Explain(sql).ToJson(), response.PlanJson);
    }

    [Fact]
    public async Task GetSecurityAudit_ReturnsRecentEvents()
    {
        var store = _fixture.TenantSecurityAuditStore!;
        var marker = "audit-" + Guid.NewGuid().ToString("N");
        store.Record(new TenantSecurityAuditEvent(
            DateTime.UtcNow,
            TenantSecurityEventType.LoginFailed,
            "tenant-x",
            "testdb",
            marker,
            "gRPC",
            IsAllowed: false,
            DecisionCode: "LOGIN_FAILED",
            Reason: "synthetic"));

        var response = await _service.GetSecurityAudit(new GetSecurityAuditRequest { MaxCount = 50 }, TestServerCallContext.Create());

        Assert.Contains(
            response.Events,
            auditEvent => auditEvent.Principal == marker
                && auditEvent.EventType == nameof(TenantSecurityEventType.LoginFailed));
        Assert.True(response.TotalRetained >= 1);
    }

    [Fact]
    public async Task StartBackup_ThenListBackups_ContainsIt()
    {
        var started = await _service.StartBackup(new StartBackupRequest { Database = "testdb" }, TestServerCallContext.Create());
        Assert.False(string.IsNullOrEmpty(started.Backup.Id));

        var list = await _service.ListBackups(new ListBackupsRequest { Database = "testdb" }, TestServerCallContext.Create());
        Assert.Contains(list.Backups, backup => backup.Id == started.Backup.Id);
    }

    [Fact]
    public async Task StartBackup_WithIncrementalKind_ChainsOntoThePreviousBackup()
    {
        var full = await _service.StartBackup(new StartBackupRequest { Database = "testdb" }, TestServerCallContext.Create());

        var incremental = await _service.StartBackup(
            new StartBackupRequest { Database = "testdb", Kind = "incremental" },
            TestServerCallContext.Create());

        // Issue #612: the kind travels over the contract and the base is reported back, so a studio can show the chain.
        Assert.Equal("incremental", incremental.Backup.Kind);
        Assert.Equal(full.Backup.Id, incremental.Backup.BaseId);
    }

    [Fact]
    public async Task VerifyBackup_WithAHealthyBackup_ReportsChecksumAndTestRestore()
    {
        var started = await _service.StartBackup(new StartBackupRequest { Database = "testdb" }, TestServerCallContext.Create());
        Assert.False(string.IsNullOrEmpty(started.Backup.ContentSha256));

        var verified = await _service.VerifyBackup(
            new VerifyBackupRequest { Database = "testdb", BackupId = started.Backup.Id },
            TestServerCallContext.Create());

        Assert.Equal("testdb", verified.Result.Database);
        Assert.Equal(started.Backup.Id, verified.Result.BackupId);
        Assert.Equal("full", verified.Result.Kind);
        Assert.True(verified.Result.ChecksumPresent);
        Assert.True(verified.Result.ChecksumVerified);
        Assert.True(verified.Result.TestRestoreValidated);

        var checksumOnly = await _service.VerifyBackup(
            new VerifyBackupRequest { Database = "testdb", BackupId = started.Backup.Id, SkipTestRestore = true },
            TestServerCallContext.Create());
        Assert.True(checksumOnly.Result.ChecksumVerified);
        Assert.False(checksumOnly.Result.TestRestoreValidated);
    }

    [Fact]
    public async Task StartBackup_WithDifferentialKindAndNoBase_IsRejectedAsInvalidArgument()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() => _service.StartBackup(
            new StartBackupRequest { Database = "testdb", Kind = "differential" },
            TestServerCallContext.Create()));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
    }

    [Fact]
    public async Task StartBackup_WithAnUnknownKind_IsRejectedAsInvalidArgument()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(() => _service.StartBackup(
            new StartBackupRequest { Database = "testdb", Kind = "snapshot" },
            TestServerCallContext.Create()));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
    }

    private Dictionary<string, Func<Task>> Invocations() => new(StringComparer.Ordinal)
    {
        ["Connect"] = () => _service.Connect(new ConnectRequest(), TestServerCallContext.Create()),
        ["Disconnect"] = () => _service.Disconnect(new DisconnectRequest(), TestServerCallContext.Create()),
        ["Ping"] = () => _service.Ping(new PingRequest(), TestServerCallContext.Create()),
        ["ExecuteQuery"] = () => _service.ExecuteQuery(new QueryRequest(), new TestServerStreamWriter<QueryResponse>(), TestServerCallContext.Create()),
        ["ExecuteNonQuery"] = () => _service.ExecuteNonQuery(new NonQueryRequest(), TestServerCallContext.Create()),
        ["ExecuteBatch"] = () => _service.ExecuteBatch(new BatchRequest(), TestServerCallContext.Create()),
        ["PrepareStatement"] = () => _service.PrepareStatement(new PrepareRequest(), TestServerCallContext.Create()),
        ["ExecutePrepared"] = () => _service.ExecutePrepared(new ExecutePreparedRequest(), new TestServerStreamWriter<QueryResponse>(), TestServerCallContext.Create()),
        ["ClosePrepared"] = () => _service.ClosePrepared(new ClosePreparedRequest(), TestServerCallContext.Create()),
        ["BeginTransaction"] = () => _service.BeginTransaction(new BeginTxRequest(), TestServerCallContext.Create()),
        ["CommitTransaction"] = () => _service.CommitTransaction(new CommitTxRequest(), TestServerCallContext.Create()),
        ["RollbackTransaction"] = () => _service.RollbackTransaction(new RollbackTxRequest(), TestServerCallContext.Create()),
        ["VectorSearch"] = () => _service.VectorSearch(new VectorSearchRequest(), new TestServerStreamWriter<VectorSearchResponse>(), TestServerCallContext.Create()),
        ["VectorSearchBatch"] = () => _service.VectorSearchBatch(new VectorSearchBatchRequest(), new TestServerStreamWriter<VectorSearchResponse>(), TestServerCallContext.Create()),
        ["GetSchema"] = () => _service.GetSchema(new SchemaRequest(), TestServerCallContext.Create()),
        ["CreateTable"] = () => _service.CreateTable(new CreateTableRequest(), TestServerCallContext.Create()),
        ["AlterTable"] = () => _service.AlterTable(new AlterTableRequest(), TestServerCallContext.Create()),
        ["DropTable"] = () => _service.DropTable(new DropTableRequest(), TestServerCallContext.Create()),
        ["CreateIndex"] = () => _service.CreateIndex(new CreateIndexRequest(), TestServerCallContext.Create()),
        ["DropIndex"] = () => _service.DropIndex(new DropIndexRequest(), TestServerCallContext.Create()),
        ["GraphTraverse"] = () => _service.GraphTraverse(new GraphTraverseRequest(), new TestServerStreamWriter<GraphTraverseResponse>(), TestServerCallContext.Create()),
        ["GraphShortestPath"] = () => _service.GraphShortestPath(new GraphShortestPathRequest(), TestServerCallContext.Create()),
        ["ExecuteAnalytics"] = () => _service.ExecuteAnalytics(new AnalyticsRequest(), TestServerCallContext.Create()),
        ["HealthCheck"] = () => _service.HealthCheck(new HealthCheckRequest(), TestServerCallContext.Create()),
        ["GetServerInfo"] = () => _service.GetServerInfo(new ServerInfoRequest(), TestServerCallContext.Create()),
        ["GetMetrics"] = () => _service.GetMetrics(new MetricsRequest(), TestServerCallContext.Create()),
        ["GetActivity"] = () => _service.GetActivity(new GetActivityRequest(), TestServerCallContext.Create()),
        ["Explain"] = () => _service.Explain(new ExplainRequest { Sql = "SELECT * FROM t" }, TestServerCallContext.Create()),
        ["GetSecurityAudit"] = () => _service.GetSecurityAudit(new GetSecurityAuditRequest(), TestServerCallContext.Create()),
        ["StartBackup"] = () => _service.StartBackup(new StartBackupRequest { Database = "testdb" }, TestServerCallContext.Create()),
        ["ListBackups"] = () => _service.ListBackups(new ListBackupsRequest { Database = "testdb" }, TestServerCallContext.Create()),
        ["RestoreBackup"] = () => _service.RestoreBackup(new RestoreBackupRequest { Database = "testdb", BackupId = "does-not-exist" }, TestServerCallContext.Create()),
        ["VerifyBackup"] = () => _service.VerifyBackup(new VerifyBackupRequest { Database = "testdb", BackupId = "does-not-exist" }, TestServerCallContext.Create()),
        ["Subscribe"] = () => _service.Subscribe(new SubscribeRequest(), new TestServerStreamWriter<ChangeNotification>(), TestServerCallContext.Create()),
        ["SubscribeChanges"] = () => _service.SubscribeChanges(new SubscribeRequest(), new TestServerStreamWriter<ChangeNotification>(), TestServerCallContext.Create()),
        ["Unsubscribe"] = () => _service.Unsubscribe(new UnsubscribeRequest(), TestServerCallContext.Create()),
    };
}
