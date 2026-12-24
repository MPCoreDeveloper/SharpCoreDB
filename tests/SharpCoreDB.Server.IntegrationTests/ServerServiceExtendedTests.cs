// <copyright file="ServerServiceExtendedTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Tests for the monitoring RPCs added in issue #555, the explicit <c>UNIMPLEMENTED</c> messages, and the bounded
/// execution helper added in issue #556.
/// </summary>
public sealed class ServerServiceExtendedTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private Core.DatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GetServerInfo_ReturnsVersionFeaturesAndDatabases()
    {
        var response = await _service.GetServerInfo(new ServerInfoRequest(), TestServerCallContext.Create());

        Assert.False(string.IsNullOrWhiteSpace(response.ServerVersion));
        Assert.Contains("SQL", response.SupportedFeatures);
        Assert.Contains(response.Databases, database => database.Name == "testdb");
        Assert.NotNull(response.Stats);
    }

    [Fact]
    public async Task GetMetrics_ReturnsNamedMetricsWithPoints()
    {
        var response = await _service.GetMetrics(new MetricsRequest(), TestServerCallContext.Create());

        Assert.NotEmpty(response.Metrics);
        Assert.Contains(response.Metrics, metric =>
            metric.Name == "sharpcoredb.requests.total" && metric.Points.Count > 0);
    }

    [Fact]
    public void ExecuteBatch_IsUnimplementedWithDetail() =>
        AssertUnimplemented(() => { _ = _service.ExecuteBatch(new BatchRequest { SessionId = _sessionId }, TestServerCallContext.Create()); });

    [Fact]
    public void PrepareStatement_IsUnimplementedWithDetail() =>
        AssertUnimplemented(() => { _ = _service.PrepareStatement(new PrepareRequest { SessionId = _sessionId }, TestServerCallContext.Create()); });

    [Fact]
    public void CreateTable_IsUnimplementedWithDetail() =>
        AssertUnimplemented(() => { _ = _service.CreateTable(new CreateTableRequest { SessionId = _sessionId }, TestServerCallContext.Create()); });

    [Fact]
    public void ExecuteAnalytics_IsUnimplementedWithDetail() =>
        AssertUnimplemented(() => { _ = _service.ExecuteAnalytics(new AnalyticsRequest { SessionId = _sessionId }, TestServerCallContext.Create()); });

    [Fact]
    public void ExecutePreparedStreaming_IsUnimplementedWithDetail() =>
        AssertUnimplemented(() =>
        {
            var writer = new TestServerStreamWriter<QueryResponse>();
            _ = _service.ExecutePrepared(new ExecutePreparedRequest { SessionId = _sessionId }, writer, TestServerCallContext.Create());
        });

    [Fact]
    public async Task ExecuteWithTimeout_FastOperation_ReturnsValue()
    {
        var value = await Core.DatabaseService.ExecuteWithTimeoutAsync(() => 42, 1000, CancellationToken.None);
        Assert.Equal(42, value);
    }

    [Fact]
    public async Task ExecuteWithTimeout_SlowOperation_ThrowsDeadlineExceeded()
    {
        // Deterministic (no wall-clock race on a loaded CI runner): the operation blocks until the test releases
        // it, so it is guaranteed to still be running when the timeout elapses.
        using var gate = new ManualResetEventSlim(initialState: false);
        try
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() =>
                Core.DatabaseService.ExecuteWithTimeoutAsync(() => { gate.Wait(); return 1; }, 30, CancellationToken.None));
            Assert.Equal(StatusCode.DeadlineExceeded, ex.StatusCode);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task ExecuteWithTimeout_CancelledToken_ThrowsCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Deterministic (no wall-clock race): the operation blocks until the test releases it, so the
        // cancellation token is guaranteed to be observed before the work completes.
        using (var withTimeoutGate = new ManualResetEventSlim(initialState: false))
        {
            try
            {
                var withTimeout = await Assert.ThrowsAsync<RpcException>(() =>
                    Core.DatabaseService.ExecuteWithTimeoutAsync(() => { withTimeoutGate.Wait(); return 1; }, 1000, cts.Token));
                Assert.Equal(StatusCode.Cancelled, withTimeout.StatusCode);
            }
            finally
            {
                withTimeoutGate.Set();
            }
        }

        // The no-timeout branch must also honour the cancellation token.
        using (var withoutTimeoutGate = new ManualResetEventSlim(initialState: false))
        {
            try
            {
                var withoutTimeout = await Assert.ThrowsAsync<RpcException>(() =>
                    Core.DatabaseService.ExecuteWithTimeoutAsync(() => { withoutTimeoutGate.Wait(); return 1; }, 0, cts.Token));
                Assert.Equal(StatusCode.Cancelled, withoutTimeout.StatusCode);
            }
            finally
            {
                withoutTimeoutGate.Set();
            }
        }
    }

    private static void AssertUnimplemented(Action call)
    {
        var ex = Assert.Throws<RpcException>(call);
        Assert.Equal(StatusCode.Unimplemented, ex.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(ex.Status.Detail));
    }
}
