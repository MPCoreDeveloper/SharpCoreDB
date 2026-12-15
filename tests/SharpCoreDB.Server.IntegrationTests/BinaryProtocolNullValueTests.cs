// <copyright file="BinaryProtocolNullValueTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A SQL NULL travels the PostgreSQL wire protocol as a DataRow cell of length -1: neither as an empty string,
/// which a client cannot tell from <c>''</c>, nor as a crash of the row writer, which closed the connection
/// when a catalog answer held a NULL (Npgsql's type loading on open hit it).
/// </summary>
public sealed class BinaryProtocolNullValueTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleQueryAsync_CatalogRowWithNullCell_ShouldSendNullAndKeepConnection()
    {
        var (cell, followUp) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS null_cells_catalog (id INTEGER, note TEXT)", cancellationToken);

            var messages = await QueryAsync(
                stream,
                "SELECT * FROM information_schema.columns WHERE table_name = 'null_cells_catalog'",
                cancellationToken);
            var names = RowDescriptionNames(Assert.Single(messages, static m => m.Type == (byte)'T'));
            var row = messages.First(static m => m.Type == (byte)'D');
            var columnDefault = DataRowCells(row)[names.IndexOf("column_default")];

            var after = await QueryAsync(stream, "SELECT 1 AS value", cancellationToken);
            return (columnDefault, after);
        });

        Assert.Null(cell);
        Assert.Contains(followUp, static m => m.Type == (byte)'D');
    }

    [Fact]
    public async Task HandleQueryAsync_SelectWithNullColumn_ShouldSendNullNotEmptyString()
    {
        var cells = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS null_cells_simple (id INTEGER, note TEXT)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO null_cells_simple VALUES (1, NULL)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO null_cells_simple VALUES (2, '')", cancellationToken);

            var messages = await QueryAsync(stream, "SELECT id, note FROM null_cells_simple ORDER BY id", cancellationToken);
            return messages.Where(static m => m.Type == (byte)'D').Select(DataRowCells).ToList();
        });

        Assert.Equal(2, cells.Count);
        Assert.Null(cells[0][1]);
        Assert.NotNull(cells[1][1]);
        Assert.Empty(cells[1][1]!);
    }

    [Fact]
    public async Task HandleExecuteAsync_SelectWithNullColumn_ShouldSendNullNotEmptyString()
    {
        var cells = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS null_cells_extended (id INTEGER, note TEXT)", cancellationToken);
            _ = await QueryAsync(stream, "INSERT INTO null_cells_extended VALUES (1, NULL)", cancellationToken);

            await stream.WriteAsync(ParsePacket(string.Empty, "SELECT id, note FROM null_cells_extended"), cancellationToken);
            await stream.WriteAsync(BindPacket(string.Empty, string.Empty), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var messages = await ReadUntilReadyAsync(stream, cancellationToken);
            return DataRowCells(Assert.Single(messages, static m => m.Type == (byte)'D'));
        });

        Assert.Null(cells[1]);
    }
}
