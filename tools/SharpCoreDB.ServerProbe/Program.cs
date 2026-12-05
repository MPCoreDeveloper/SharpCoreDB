// <copyright file="Program.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Globalization;
using System.Net.Http;
using Grpc.Core;
using Grpc.Net.Client;
using SharpCoreDB.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.ServerProbe;

/// <summary>
/// Consumer-shaped release probe (issue #553). Runs against a server image/instance using only the client stack and
/// exits non-zero when any assertion fails, so a broken image cannot get its release tag. Configuration is
/// environment-driven: <c>SHARPCOREDB_SERVER</c>, <c>SHARPCOREDB_DATABASE</c>, <c>SHARPCOREDB_USER</c>,
/// <c>SHARPCOREDB_PASSWORD</c>, <c>SHARPCOREDB_TLS</c> and optional <c>SHARPCOREDB_EXPECTED_VERSION</c>.
/// </summary>
internal static class Program
{
    private static int _failures;

    public static async Task<int> Main()
    {
        var server = Env("SHARPCOREDB_SERVER", "localhost:5001");
        var database = Env("SHARPCOREDB_DATABASE", "master");
        var user = Env("SHARPCOREDB_USER", "admin");
        var password = Env("SHARPCOREDB_PASSWORD", string.Empty);
        var useTls = Env("SHARPCOREDB_TLS", "true");
        var expectedVersion = Environment.GetEnvironmentVariable("SHARPCOREDB_EXPECTED_VERSION");

        // The docs and the wrapper both hand the probe a host:port, but the ADO.NET connection string wants
        // them apart: "Server=localhost:5001" plus the default Port produced "https://localhost:5001:5001"
        // and "Invalid port specified". PreferHttp3=false keeps the probe on HTTP/2 over TCP, which is what
        // the published image serves — the samples publish TCP only, so a QUIC/HTTP3 attempt fails with
        // "a socket operation was attempted to an unreachable host".
        var (host, port) = SplitHostPort(server);
        var connectionString =
            $"Server={host};Port={port};Database={database};Username={user};Password={password};SSL={useTls};PreferHttp3=false";

        Console.WriteLine($"SharpCoreDB.ServerProbe → {server} db={database}");

        await using var connection = new SharpCoreDBConnection(connectionString);
        try
        {
            await connection.OpenAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL connect: {ex.Message}");
            return 1;
        }

        var table = "probe_" + Guid.NewGuid().ToString("N")[..8];

        await Check("connect + token (#550)", async () =>
        {
            Expect(!string.IsNullOrEmpty(connection.SessionId), "session id missing");
            Expect(!string.IsNullOrEmpty(connection.AccessToken), "access token missing");
            if (!string.IsNullOrWhiteSpace(expectedVersion))
            {
                Expect(connection.ServerVersion == expectedVersion,
                    $"server version '{connection.ServerVersion}' != expected '{expectedVersion}'");
            }

            await Task.CompletedTask;
        });

        await Check("create table + single insert (#557)", async () =>
        {
            await NonQuery(connection, $"CREATE TABLE {table} (id INTEGER PRIMARY KEY, note TEXT NOT NULL, score REAL)");
            var rows = await NonQuery(connection, $"INSERT INTO {table} (id, note, score) VALUES (1, 'a', 1.5)");
            Expect(rows == 1, $"single insert rowsAffected={rows}, expected 1");
        });

        await Check("multi-row insert rowsAffected (#557)", async () =>
        {
            var rows = await NonQuery(connection,
                $"INSERT INTO {table} (id, note, score) VALUES (2, 'b', 2.5), (3, 'c', 3.5)");
            Expect(rows == 2, $"multi-row insert rowsAffected={rows}, expected 2");
        });

        await Check("multi-row update rowsAffected (#557)", async () =>
        {
            var rows = await NonQuery(connection, $"UPDATE {table} SET score = 9.5 WHERE id >= 2");
            Expect(rows == 2, $"multi-row update rowsAffected={rows}, expected 2");
        });

        await Check("zero-row projection (#554)", async () =>
        {
            await using var reader = await Reader(connection, $"SELECT id, note FROM {table} WHERE 1 = 0");
            await reader.ReadAsync();
            Expect(reader.FieldCount == 2, $"fieldCount={reader.FieldCount}, expected 2");
            if (reader.FieldCount == 2)
            {
                Expect(reader.GetName(0).Equals("id", StringComparison.OrdinalIgnoreCase), $"col0='{reader.GetName(0)}'");
                Expect(reader.GetName(1).Equals("note", StringComparison.OrdinalIgnoreCase), $"col1='{reader.GetName(1)}'");
            }
        });

        await Check("real column type (#556)", async () =>
        {
            await using var reader = await Reader(connection, $"SELECT score FROM {table} WHERE id = 1");
            await reader.ReadAsync();
            Expect(reader.FieldCount == 1, "expected one column");
            Expect(reader.GetFieldType(0) != typeof(string), "REAL column reported as string");
        });

        await Check("sqlite_master projection + names (#558)", async () =>
        {
            await using var reader = await Reader(connection, "SELECT name FROM sqlite_master WHERE type = 'table'");
            var names = new List<string>();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetValue(0)?.ToString() ?? string.Empty);
            }

            Expect(reader.FieldCount == 1, $"fieldCount={reader.FieldCount}, expected 1");
            Expect(names.Contains(table), $"table '{table}' missing from sqlite_master: [{string.Join(", ", names)}]");
        });

        await Check("GetSchema (#559)", async () =>
        {
            var schema = await connection.GetSchemaAsync(table, includeIndexes: true, includeConstraints: true);
            var descriptor = schema.Tables.FirstOrDefault(t => t.Name.Equals(table, StringComparison.OrdinalIgnoreCase));
            Expect(descriptor is not null, $"table '{table}' missing from GetSchema");
            Expect(descriptor!.Columns.Count >= 2, $"columns={descriptor.Columns.Count}");
        });

        await Check("transaction rollback (#560)", async () =>
        {
            var before = await Count(connection, table);
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await NonQuery(connection, $"INSERT INTO {table} (id, note, score) VALUES (99, 'ghost', 0)");
                await transaction.RollbackAsync();
            }

            var after = await Count(connection, table);
            Expect(after == before, $"rollback kept a row: before={before}, after={after}");
        });

        await Check("graceful close releases an open transaction (#566)", async () =>
        {
            await CheckGracefulCloseReleasesTransaction(connectionString);
        });

        await Check("monitoring + unimplemented surface (#555)", async () =>
        {
            await CheckRpcSurface(server, useTls, connection);
        });

        try
        {
            await NonQuery(connection, $"DROP TABLE {table}");
        }
        catch
        {
            // Best-effort cleanup.
        }

        Console.WriteLine(_failures == 0 ? "PROBE OK" : $"PROBE FAILED ({_failures} checks)");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task Check(string name, Func<Task> body)
    {
        try
        {
            await body();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL {name}: {ex.Message}");
        }
    }

    private static async Task<int> NonQuery(SharpCoreDBConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<SharpCoreDBDataReader> Reader(SharpCoreDBConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteReaderAsync();
    }

    private static async Task<long> Count(SharpCoreDBConnection connection, string table)
    {
        await using var reader = await Reader(connection, $"SELECT COUNT(*) FROM {table}");
        if (await reader.ReadAsync())
        {
            return Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
        }

        return -1;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static string Env(string key, string fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : fallback;

    /// <summary>
    /// Splits the probe's <c>SHARPCOREDB_SERVER</c> value into the host and port the connection string needs.
    /// Accepts a bare host, <c>host:port</c> (the documented form and the wrapper's form) and a full URI.
    /// </summary>
    /// <param name="server">The server value, for example <c>localhost:5001</c>.</param>
    /// <returns>The host and the port, defaulting the port to <c>5001</c> when the value carries none.</returns>
    private static (string Host, string Port) SplitHostPort(string server)
    {
        if (server.Contains("://", StringComparison.Ordinal))
        {
            var uri = new Uri(server);
            return (uri.Host, uri.Port > 0 ? uri.Port.ToString(CultureInfo.InvariantCulture) : "5001");
        }

        var separator = server.LastIndexOf(':');
        return separator > 0
            ? (server[..separator], server[(separator + 1)..])
            : (server, "5001");
    }

    /// <summary>
    /// Issue #566: a connection that closes gracefully must end its server session, releasing the shared
    /// storage transaction it holds so a later client can begin one without waiting for the 30-minute reaper.
    /// Before the fix the .NET client never sent <c>Disconnect</c> on <c>DisposeAsync</c>, so the next
    /// <c>BeginTransaction</c> failed with <c>"Batch update already active."</c> until expiry. The
    /// vanished-client path (#563, no close at all) is pinned in-process by <c>SessionAbandonmentTests</c>;
    /// waiting out the reaper does not belong in a release gate.
    /// </summary>
    private static async Task CheckGracefulCloseReleasesTransaction(string connectionString)
    {
        await using (var holder = new SharpCoreDBConnection(connectionString))
        {
            await holder.OpenAsync();
            _ = await holder.BeginTransactionAsync(); // deliberately left open; DisposeAsync must end the session
        }

        await using var contender = new SharpCoreDBConnection(connectionString);
        await contender.OpenAsync();
        await using var transaction = await contender.BeginTransactionAsync();
        await transaction.RollbackAsync();
    }

    /// <summary>
    /// Exercises the monitoring RPCs and asserts that a still-unimplemented RPC answers <c>Unimplemented</c> with a
    /// non-empty detail (issue #555). Uses a raw protocol client because the ADO.NET client does not wrap these.
    /// </summary>
    private static async Task CheckRpcSurface(string server, string useTls, SharpCoreDBConnection connection)
    {
        var scheme = useTls.Equals("true", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        var address = server.Contains("://", StringComparison.Ordinal) ? server : $"{scheme}://{server}";

        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

        using var channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = handler });
        var client = new DatabaseService.DatabaseServiceClient(channel);

        var headers = new Metadata();
        if (!string.IsNullOrEmpty(connection.AccessToken))
        {
            headers.Add("authorization", $"Bearer {connection.AccessToken}");
        }

        var info = await client.GetServerInfoAsync(new ServerInfoRequest(), headers);
        Expect(!string.IsNullOrEmpty(info.ServerVersion), "GetServerInfo returned no version");
        Expect(info.SupportedFeatures.Count > 0, "GetServerInfo returned no supported features");

        var metrics = await client.GetMetricsAsync(new MetricsRequest(), headers);
        Expect(metrics.Metrics.Count > 0, "GetMetrics returned no metrics");

        try
        {
            await client.ExecuteBatchAsync(new BatchRequest { SessionId = connection.SessionId ?? string.Empty }, headers);
            throw new InvalidOperationException("ExecuteBatch unexpectedly succeeded; expected Unimplemented");
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
        {
            Expect(!string.IsNullOrWhiteSpace(ex.Status.Detail), "Unimplemented status has an empty detail");
        }
    }

}
