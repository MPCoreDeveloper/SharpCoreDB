// <copyright file="NpgsqlInteropTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Drives the binary protocol endpoint with a real PostgreSQL client, Npgsql, end to end: what the byte-level tests
/// pin message by message is checked here as an application sees it, through the type loading on open, parameters,
/// prepared statements, row counts, transactions and batches.
/// </summary>
public sealed class NpgsqlInteropTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS interop_rows (id INTEGER, note TEXT, amount REAL)");
        await ExecuteAsync(connection, "DELETE FROM interop_rows");
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task OpenAsync_LoadsTypesAndAnswersAQuery()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT 1 AS one", connection);

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync(Token), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ExecuteReaderAsync_WithParameters_ReadsTypedValues()
    {
        await using var connection = await OpenAsync();
        await InsertAsync(connection, (1, "one", 1.5), (2, "two", 2.5));

        await using var command = new NpgsqlCommand("SELECT id, note, amount FROM interop_rows WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", 2);
        await using var reader = await command.ExecuteReaderAsync(Token);

        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal(2, reader.GetInt32(0));
        Assert.Equal("two", reader.GetString(1));
        Assert.Equal(2.5, Convert.ToDouble(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(await reader.ReadAsync(Token));
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_Update_ReturnsTheRowsChanged()
    {
        await using var connection = await OpenAsync();
        await InsertAsync(connection, (1, "one", 1.5), (2, "two", 2.5), (3, "three", 3.5));

        await using var command = new NpgsqlCommand("UPDATE interop_rows SET note = 'x' WHERE id >= @from", connection);
        command.Parameters.AddWithValue("from", 2);

        Assert.Equal(2, await command.ExecuteNonQueryAsync(Token));
    }

    [Fact]
    public async Task PrepareAsync_StatementWithLimitParameter_ExecutesRepeatedly()
    {
        await using var connection = await OpenAsync();
        await InsertAsync(connection, (1, "one", 1.5), (2, "two", 2.5), (3, "three", 3.5));

        await using var command = new NpgsqlCommand("SELECT id, note FROM interop_rows ORDER BY id LIMIT @n", connection);
        var limit = command.Parameters.Add("n", NpgsqlTypes.NpgsqlDbType.Integer);
        await command.PrepareAsync(Token);

        foreach (var n in new[] { 1, 3 })
        {
            limit.Value = n;
            List<(int Id, string Note)> rows = [];
            await using (var reader = await command.ExecuteReaderAsync(Token))
            {
                while (await reader.ReadAsync(Token))
                {
                    rows.Add((reader.GetInt32(0), reader.GetString(1)));
                }
            }

            Assert.Equal(n, rows.Count);
            Assert.Equal((1, "one"), rows[0]);
        }
    }

    [Fact]
    public async Task BeginTransactionAsync_RollbackThenCommit_KeepsOnlyTheCommittedWrite()
    {
        await using var connection = await OpenAsync();

        await using (var rolledBack = await connection.BeginTransactionAsync(Token))
        {
            await InsertAsync(connection, (1, "rolled back", 1.0));
            await rolledBack.RollbackAsync(Token);
        }

        await using (var committed = await connection.BeginTransactionAsync(Token))
        {
            await InsertAsync(connection, (2, "committed", 2.0));
            await committed.CommitAsync(Token);
        }

        await using var other = await OpenAsync();
        Assert.Equal([2], await IdsAsync(other));
    }

    [Fact]
    public async Task ExecuteBatchAsync_StatementFails_RollsBackTheWholeBatch()
    {
        await using var connection = await OpenAsync();
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("INSERT INTO interop_rows VALUES (1, 'one', 1.0)"),
                new NpgsqlBatchCommand("SELECT * FROM interop_missing_table"),
                new NpgsqlBatchCommand("INSERT INTO interop_rows VALUES (2, 'two', 2.0)"),
            },
        };

        _ = await Assert.ThrowsAsync<PostgresException>(() => batch.ExecuteNonQueryAsync(Token));
        Assert.Empty(await IdsAsync(connection));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, params (int Id, string Note, double Amount)[] rows)
    {
        foreach (var (id, note, amount) in rows)
        {
            await using var command = new NpgsqlCommand("INSERT INTO interop_rows VALUES (@id, @note, @amount)", connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("note", note);
            command.Parameters.AddWithValue("amount", amount);
            _ = await command.ExecuteNonQueryAsync(Token);
        }
    }

    private static async Task<List<int>> IdsAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT id FROM interop_rows ORDER BY id", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        List<int> ids = [];
        while (await reader.ReadAsync(Token))
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    /// <summary>
    /// A loopback listener that hands each connection Npgsql opens to the fixture's binary protocol handler.
    /// </summary>
    private sealed class NpgsqlLoopbackServer : IAsyncDisposable
    {
        private const string FixtureUser = "admin";
        private const string FixtureUserSecret = "admin123"; // the fixture's test user, as AuthenticationTests uses it

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;

        public NpgsqlLoopbackServer(TestServerFixture fixture)
        {
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            ConnectionString = new NpgsqlConnectionStringBuilder
            {
                Host = IPAddress.Loopback.ToString(),
                Port = port,
                Username = FixtureUser,
                Password = FixtureUserSecret,
                Database = "testdb",
                SslMode = SslMode.Disable,
                Pooling = false,
                Timeout = 15,
                CommandTimeout = 30,
            }.ConnectionString;
            _acceptLoop = AcceptAsync(fixture);
        }

        public string ConnectionString { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The listener stopped.
            }

            await Task.WhenAll(_connections);
            _stop.Dispose();
        }

        private async Task AcceptAsync(TestServerFixture fixture)
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_connections)
                {
                    _connections.Add(ServeAsync(fixture, client));
                }
            }
        }

        private async Task ServeAsync(TestServerFixture fixture, TcpClient client)
        {
            using (client)
            {
                await using var handler = fixture.CreateBinaryProtocolHandler();
                await handler.HandleConnectionAsync(client, _stop.Token);
            }
        }
    }
}
