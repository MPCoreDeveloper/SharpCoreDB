// <copyright file="BinaryProtocolDescribeStatementTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Buffers.Binary;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Describe of a <b>statement</b> (<c>'S'</c>, what Npgsql's <c>Prepare()</c> sends) is answered from the statement's
/// projection and the live schema, without running it: nothing is bound yet, so a run reads every <c>$n</c> as NULL.
/// A client then decodes every later Execute of the statement with the types that description gave, so Execute sends
/// its values in them.
/// </summary>
public sealed class BinaryProtocolDescribeStatementTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task HandleDescribeAsync_StatementWithParameterInLimit_DescribesItsColumns()
    {
        var messages = await DescribeStatementAsync("SELECT id, note FROM describe_stmt ORDER BY id LIMIT $1");

        var fields = RowDescriptionFields(Assert.Single(messages, static m => m.Type == (byte)'T'));
        Assert.Equal(["id", "note"], fields.Select(static f => f.Name));
        Assert.Equal([23, 25], fields.Select(static f => f.TypeOid));
    }

    [Theory]
    [InlineData("SELECT id, note FROM describe_stmt WHERE id > $1 ORDER BY id")]
    [InlineData("SELECT COUNT(*) AS n FROM describe_stmt WHERE id > $1")]
    public async Task HandleExecuteAsync_PreparedStatement_SendsValuesInTheDescribedTypes(string sql)
    {
        var (fields, rows) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);

            // Prepare: Parse and Describe the statement, as Npgsql's Prepare() does.
            await stream.WriteAsync(ParsePacket("s1", sql), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', "s1"), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var described = RowDescriptionFields((await ReadUntilReadyAsync(stream, cancellationToken)).Single(static m => m.Type == (byte)'T'));

            // Execute it later, binary results, without describing the portal: the client decodes with `described`.
            await stream.WriteAsync(BindPacket(string.Empty, "s1", [1], "0"), cancellationToken);
            await stream.WriteAsync(ExecutePacket(string.Empty), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            var executed = await ReadUntilReadyAsync(stream, cancellationToken);
            return (described, executed.Where(static m => m.Type == (byte)'D').Select(DataRowCells).ToList());
        });

        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            Assert.Equal(fields.Count, row.Count);
            for (var i = 0; i < row.Count; i++)
            {
                // Each cell decodes as the described type says: it has exactly that type's binary width.
                var cell = row[i];
                Assert.NotNull(cell);
                switch (fields[i].TypeOid)
                {
                    case 23: Assert.Equal(4, cell.Length); break;
                    case 20 or 701: Assert.Equal(8, cell.Length); break;
                    case 25: Assert.True(Encoding.UTF8.GetString(cell).Length > 0); break;
                    default: Assert.Fail($"unexpected type {fields[i].TypeOid} for {fields[i].Name}"); break;
                }
            }
        }

        if (sql.Contains("COUNT", StringComparison.Ordinal))
        {
            var count = fields[0].TypeOid switch
            {
                20 => BinaryPrimitives.ReadInt64BigEndian(rows[0][0]),
                23 => BinaryPrimitives.ReadInt32BigEndian(rows[0][0]),
                _ => long.Parse(Encoding.UTF8.GetString(rows[0][0]!), System.Globalization.CultureInfo.InvariantCulture),
            };
            Assert.Equal(2, count);
        }
    }

    private async Task<List<BackendMessage>> DescribeStatementAsync(string sql)
        => await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            await CreateFixtureAsync(stream, cancellationToken);
            await stream.WriteAsync(ParsePacket("s1", sql), cancellationToken);
            await stream.WriteAsync(DescribePacket('S', "s1"), cancellationToken);
            await stream.WriteAsync(SyncPacket(), cancellationToken);
            return await ReadUntilReadyAsync(stream, cancellationToken);
        });

    private static async Task CreateFixtureAsync(System.Net.Sockets.NetworkStream stream, CancellationToken cancellationToken)
    {
        _ = await QueryAsync(stream, "CREATE TABLE IF NOT EXISTS describe_stmt (id INTEGER, note TEXT)", cancellationToken);
        _ = await QueryAsync(stream, "DELETE FROM describe_stmt", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO describe_stmt VALUES (1, 'one')", cancellationToken);
        _ = await QueryAsync(stream, "INSERT INTO describe_stmt VALUES (2, 'two')", cancellationToken);
    }
}
