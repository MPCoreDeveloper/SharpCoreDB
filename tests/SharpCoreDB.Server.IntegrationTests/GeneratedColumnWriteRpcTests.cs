// <copyright file="GeneratedColumnWriteRpcTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The gRPC half of the generated-column write rule: <c>ExecuteNonQuery</c> runs the engine's statement path, so an
/// INSERT naming a computed column and an UPDATE assigning one fail with SQLite's message, and writes that leave the
/// column to the database succeed.
/// </summary>
public sealed class GeneratedColumnWriteRpcTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS gen_writes (id INTEGER PRIMARY KEY, qty INTEGER, " +
            "doubled INTEGER GENERATED ALWAYS AS (qty * 2) STORED)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task ExecuteNonQuery_WritingAGeneratedColumn_IsRefused_OtherWritesSucceed()
    {
        var insert = await Assert.ThrowsAsync<RpcException>(
            () => NonQuery("INSERT INTO gen_writes (id, qty, doubled) VALUES (1, 3, 99)"));
        Assert.Contains("cannot INSERT into generated column \"doubled\"", insert.Status.Detail, StringComparison.Ordinal);

        await NonQuery("INSERT INTO gen_writes VALUES (1, 3)");

        var update = await Assert.ThrowsAsync<RpcException>(() => NonQuery("UPDATE gen_writes SET doubled = 99"));
        Assert.Contains("cannot UPDATE generated column \"doubled\"", update.Status.Detail, StringComparison.Ordinal);

        await NonQuery("UPDATE gen_writes SET qty = 10 WHERE id = 1");
    }

    private Task<NonQueryResponse> NonQuery(string sql) =>
        _service.ExecuteNonQuery(new NonQueryRequest { SessionId = _sessionId, Sql = sql }, TestServerCallContext.Create());
}
