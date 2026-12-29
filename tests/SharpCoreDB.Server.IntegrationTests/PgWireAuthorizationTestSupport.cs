// <copyright file="PgWireAuthorizationTestSupport.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Globalization;
using System.Text;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Shared wire-level helpers for authorization regression tests.</summary>
internal static class PgWireAuthorizationTestSupport
{
    public const string ReaderPassword = "reader123";
    public const string WriterPassword = "writer123";
    public const string AdminPassword = "admin123";

    public static char Status(List<BackendMessage> messages) => (char)messages[^1].Payload[0];

    public static Dictionary<string, string> ParameterStatuses(List<BackendMessage> messages)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages.Where(static m => m.Type == (byte)'S'))
        {
            var fields = Encoding.UTF8.GetString(message.Payload).Split('\0');
            if (fields.Length >= 2)
            {
                values[fields[0]] = fields[1];
            }
        }

        return values;
    }

    public static string? SingleTextCell(List<BackendMessage> messages)
    {
        var row = messages.FirstOrDefault(static m => m.Type == (byte)'D');
        if (row.Payload is null)
        {
            return null;
        }

        var cells = DataRowCells(row);
        return cells.Count == 0 || cells[0] is null ? null : Encoding.UTF8.GetString(cells[0]!);
    }

    public static string? SqlState(List<BackendMessage> messages)
    {
        var error = messages.FirstOrDefault(static m => m.Type == (byte)'E');
        return error.Payload is null
            ? null
            : Encoding.UTF8.GetString(error.Payload).Split('\0').FirstOrDefault(static f => f.StartsWith('C'))?[1..];
    }

    public static async Task<List<BackendMessage>> SimpleAsync(
        Stream stream,
        string sql,
        CancellationToken cancellationToken)
        => await QueryAsync(stream, sql, cancellationToken);

    public static async Task<List<BackendMessage>> ExtendedAsync(
        Stream stream,
        string sql,
        CancellationToken cancellationToken,
        bool describePortal = true)
    {
        var packets = new List<byte[]>
        {
            ParsePacket(string.Empty, sql),
            BindPacket(string.Empty, string.Empty),
        };
        if (describePortal)
        {
            packets.Add(DescribePacket('P', string.Empty));
        }

        packets.Add(ExecutePacket(string.Empty));
        packets.Add(SyncPacket());
        return await SendAsync(stream, cancellationToken, [.. packets]);
    }

    public static async Task<List<BackendMessage>> SendAsync(
        Stream stream,
        CancellationToken cancellationToken,
        params byte[][] packets)
    {
        foreach (var packet in packets)
        {
            await stream.WriteAsync(packet, cancellationToken);
        }

        return await ReadUntilReadyAsync(stream, cancellationToken);
    }

    public static async Task<List<BackendMessage>> AdminSimpleAsync(
        TestServerFixture fixture,
        string sql,
        CancellationToken cancellationToken)
        => await ConverseAsync(fixture, async (stream, token) =>
        {
            await StartAsync(stream, token);
            return await SimpleAsync(stream, sql, token);
        });

    public static async Task<long> CountRowsAsync(TestServerFixture fixture, string table)
    {
        var rows = await fixture.QuerySetupSqlAsync($"SELECT COUNT(*) AS c FROM {table}");
        return Convert.ToInt64(rows[0].Values.First(), CultureInfo.InvariantCulture);
    }

    public static async Task<string> NextSequenceValueAsync(TestServerFixture fixture, string sequence)
    {
        var rows = await fixture.QuerySetupSqlAsync($"SELECT nextval('{sequence}') AS n");
        return Convert.ToString(rows[0].Values.First(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static async Task<string> ScalarAsync(TestServerFixture fixture, string sql)
    {
        var rows = await fixture.QuerySetupSqlAsync(sql);
        return Convert.ToString(rows[0].Values.First(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static async Task SeedTableAsync(TestServerFixture fixture)
    {
        await fixture.ExecuteSetupSqlAsync("CREATE TABLE auth_notes (id INTEGER PRIMARY KEY, tenant_id TEXT, value INTEGER)");
        await fixture.ExecuteSetupSqlAsync("INSERT INTO auth_notes VALUES (1, 'acme', 10)");
        await fixture.ExecuteSetupSqlAsync("INSERT INTO auth_notes VALUES (2, 'globex', 20)");
    }
}
