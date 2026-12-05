// <copyright file="ServerDataPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Behavioural tests for the server data path fixes: real transactions (#560), real <c>rowsAffected</c> (#557),
/// zero-row projection (#554), real column types (#556) and <c>sqlite_master</c> over gRPC (#558).
/// </summary>
public sealed class ServerDataPathTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private Core.DatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;
        await SetupAsync("CREATE TABLE IF NOT EXISTS tx_probe (id INTEGER PRIMARY KEY, v INTEGER)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task CommitWithoutBegin_ThrowsFailedPrecondition()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => _service.CommitTransaction(
            new CommitTxRequest { SessionId = _sessionId, TransactionId = "none" }, TestServerCallContext.Create()));
        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    }

    [Fact]
    public async Task RollbackWithoutBegin_ThrowsFailedPrecondition()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => _service.RollbackTransaction(
            new RollbackTxRequest { SessionId = _sessionId, TransactionId = "none" }, TestServerCallContext.Create()));
        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    }

    [Fact]
    public async Task BeginTwice_SecondThrowsFailedPrecondition()
    {
        var context = TestServerCallContext.Create();
        var begin = await _service.BeginTransaction(new BeginTxRequest { SessionId = _sessionId }, context);
        try
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() =>
                _service.BeginTransaction(new BeginTxRequest { SessionId = _sessionId }, context));
            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
        }
        finally
        {
            await _service.RollbackTransaction(
                new RollbackTxRequest { SessionId = _sessionId, TransactionId = begin.TransactionId }, context);
        }
    }

    [Fact]
    public async Task CommitWithWrongTransactionId_ThrowsFailedPrecondition()
    {
        var context = TestServerCallContext.Create();
        var begin = await _service.BeginTransaction(new BeginTxRequest { SessionId = _sessionId }, context);
        try
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => _service.CommitTransaction(
                new CommitTxRequest { SessionId = _sessionId, TransactionId = "wrong" }, context));
            Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
        }
        finally
        {
            await _service.RollbackTransaction(
                new RollbackTxRequest { SessionId = _sessionId, TransactionId = begin.TransactionId }, context);
        }
    }

    [Fact]
    public async Task Rollback_DiscardsInsertedRow()
    {
        var context = TestServerCallContext.Create();
        var begin = await _service.BeginTransaction(new BeginTxRequest { SessionId = _sessionId }, context);
        await NonQueryAsync("INSERT INTO tx_probe (id, v) VALUES (99, 1)");
        await _service.RollbackTransaction(
            new RollbackTxRequest { SessionId = _sessionId, TransactionId = begin.TransactionId }, context);

        Assert.Equal(0L, await CountAsync("tx_probe"));
    }

    [Fact]
    public async Task MultiRowInsert_ReportsTwoRowsAffected()
    {
        var response = await NonQueryAsync("INSERT INTO tx_probe (id, v) VALUES (1, 10), (2, 20)");
        Assert.Equal(2L, response.RowsAffected);
    }

    [Fact]
    public async Task MultiRowUpdate_ReportsTwoRowsAffected()
    {
        await NonQueryAsync("INSERT INTO tx_probe (id, v) VALUES (1, 10), (2, 20)");
        var response = await NonQueryAsync("UPDATE tx_probe SET v = v + 1 WHERE id >= 1");
        Assert.Equal(2L, response.RowsAffected);
    }

    [Fact]
    public async Task ZeroRowQuery_ReturnsProjectionColumns()
    {
        var writer = await QueryAsync("SELECT id, v FROM tx_probe WHERE 1 = 0");

        var metadata = writer.Responses[0];
        Assert.Equal(2, metadata.Columns.Count);
        Assert.Equal("id", metadata.Columns[0].Name);
        Assert.Equal("v", metadata.Columns[1].Name);
        Assert.Equal(0, writer.Responses.Sum(response => response.Rows.Count));
    }

    [Fact]
    public async Task RealColumn_ReportsNumericType()
    {
        await SetupAsync("CREATE TABLE IF NOT EXISTS ty_probe (id INTEGER, score REAL)");
        await NonQueryAsync("INSERT INTO ty_probe (id, score) VALUES (1, 1.5)");

        var writer = await QueryAsync("SELECT score FROM ty_probe");
        Assert.Equal(SharpCoreDB.Server.Protocol.DataType.Real, writer.Responses[0].Columns[0].Type);
    }

    [Fact]
    public async Task SqliteMasterQuery_ReturnsNamesWithColumnName()
    {
        await SetupAsync("CREATE TABLE IF NOT EXISTS sm_service (id INTEGER)");

        var writer = await QueryAsync("SELECT name FROM sqlite_master WHERE type = 'table'");
        var metadata = writer.Responses[0];
        Assert.Equal(1, metadata.Columns.Count);
        Assert.Equal("name", metadata.Columns[0].Name);

        var names = writer.Responses.SelectMany(response => response.Rows)
            .Select(row => row.Values[0].StringValue)
            .ToList();
        Assert.Contains("sm_service", names);
    }

    private async Task SetupAsync(string sql)
    {
        var database = _fixture.DatabaseRegistry!.GetDatabase("testdb")!;
        await using var connection = await database.GetConnectionAsync();
        connection.Database.ExecuteSQL(sql);
    }

    private async Task<NonQueryResponse> NonQueryAsync(string sql) =>
        await _service.ExecuteNonQuery(
            new NonQueryRequest { SessionId = _sessionId, Sql = sql },
            TestServerCallContext.Create());

    private async Task<TestServerStreamWriter<QueryResponse>> QueryAsync(string sql)
    {
        var writer = new TestServerStreamWriter<QueryResponse>();
        await _service.ExecuteQuery(
            new QueryRequest { SessionId = _sessionId, Sql = sql },
            writer,
            TestServerCallContext.Create());
        return writer;
    }

    private async Task<long> CountAsync(string table)
    {
        var writer = await QueryAsync($"SELECT COUNT(*) FROM {table}");
        var value = writer.Responses.SelectMany(response => response.Rows).First().Values[0];
        return value.ValueCase switch
        {
            ParameterValue.ValueOneofCase.IntValue => value.IntValue,
            ParameterValue.ValueOneofCase.LongValue => value.LongValue,
            ParameterValue.ValueOneofCase.StringValue when long.TryParse(value.StringValue, out var parsed) => parsed,
            _ => -1,
        };
    }
}
