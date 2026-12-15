// <copyright file="BinaryProtocolMultiStatementTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A simple query holding several statements is answered statement by statement, each with its own result and
/// CommandComplete, and one ReadyForQuery at the end; an error ends the query, and the statements after it do not
/// run. Npgsql's type loading on open is such a query, of four statements.
/// </summary>
public sealed class BinaryProtocolMultiStatementTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleQueryAsync_TwoSelects_ShouldAnswerEachWithItsOwnResult()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS multi_two (id INTEGER, note TEXT)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO multi_two VALUES (1, 'one')", cancellationToken);
            return await QueryAsync(stream, "SELECT id FROM multi_two; SELECT note FROM multi_two", cancellationToken);
        });

        Assert.Equal("TDCTDCZ", Types(messages));
        var rows = messages.Where(static m => m.Type == (byte)'D').Select(DataRowCells).ToList();
        Assert.Equal("1", Encoding.UTF8.GetString(rows[0][0]!));
        Assert.Equal("one", Encoding.UTF8.GetString(rows[1][0]!));
    }

    [Fact]
    public async Task HandleQueryAsync_SemicolonInsideLiteralAndComment_ShouldNotSplitThere()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS multi_literal (note TEXT)", cancellationToken);
            return await QueryAsync(
                stream,
                "INSERT INTO multi_literal VALUES ('a;b'); -- x;y\nSELECT note FROM multi_literal",
                cancellationToken);
        });

        Assert.Equal("CTDCZ", Types(messages));
        Assert.Equal("a;b", Encoding.UTF8.GetString(DataRowCells(messages.Single(static m => m.Type == (byte)'D'))[0]!));
    }

    [Fact]
    public async Task HandleQueryAsync_ErrorInSecondStatement_ShouldStopBeforeTheThird()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS multi_error (id INTEGER)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO multi_error VALUES (1)", cancellationToken);
            return await QueryAsync(
                stream,
                "SELECT id FROM multi_error; SELECT id FROM multi_error_missing; INSERT INTO multi_error VALUES (3)",
                cancellationToken);
        });

        Assert.Equal("TDCEZ", Types(messages));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ; ")]
    [InlineData("-- nothing")]
    public async Task HandleQueryAsync_NoStatement_ShouldSendEmptyQueryResponse(string sql)
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await QueryAsync(stream, sql, cancellationToken);
        });

        Assert.Equal("IZ", Types(messages));
    }

    [Fact]
    public async Task HandleQueryAsync_SelectAfterLeadingComment_ShouldReturnItsRows()
    {
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS multi_comment (id INTEGER)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO multi_comment VALUES (7)", cancellationToken);
            return await QueryAsync(stream, "-- the rows\nSELECT id FROM multi_comment", cancellationToken);
        });

        Assert.Equal("TDCZ", Types(messages));
    }

    private static string Types(List<BackendMessage> messages)
        => Encoding.ASCII.GetString([.. messages.Where(static m => m.Type is not ((byte)'N' or (byte)'S')).Select(static m => m.Type)]);
}
