// <copyright file="SequenceSchemaRpcTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #874, the gRPC half of section 1: <c>SchemaResponse</c> had no sequences and <c>SchemaRequest</c> no way to
/// ask for them, so a network client could not list or export a <c>CREATE SEQUENCE</c>. Sequences are opt-in through
/// <c>include_sequences</c>, like procedures.
/// </summary>
public sealed class SequenceSchemaRpcTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE IF NOT EXISTS rpc_order_seq START WITH 10 INCREMENT BY 5");
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE IF NOT EXISTS rpc_fresh_seq");
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS rpc_seq_t (id INTEGER PRIMARY KEY)");
        await _fixture.ExecuteSetupSqlAsync("INSERT INTO rpc_seq_t (id) VALUES (NEXT VALUE FOR rpc_order_seq)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GetSchema_WithIncludeSequences_ReportsDefinitionCurrentValueAndScript()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, IncludeSequences = true },
            TestServerCallContext.Create());

        var order = Assert.Single(response.Sequences, s => s.Name == "rpc_order_seq");
        Assert.Equal("public", order.Schema);
        Assert.Equal(10, order.StartWith);
        Assert.Equal(5, order.IncrementBy);
        Assert.True(order.HasCurrentValue);
        Assert.Equal(10, order.CurrentValue);
        Assert.Equal("CREATE SEQUENCE rpc_order_seq START WITH 10 INCREMENT BY 5", order.CreateScript);

        var fresh = Assert.Single(response.Sequences, s => s.Name == "rpc_fresh_seq");
        Assert.False(fresh.HasCurrentValue);
        Assert.Equal(1, fresh.StartWith);
    }

    [Fact]
    public async Task GetSchema_WithoutIncludeSequences_ReportsNoSequences()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId },
            TestServerCallContext.Create());

        Assert.Empty(response.Sequences);
    }
}
