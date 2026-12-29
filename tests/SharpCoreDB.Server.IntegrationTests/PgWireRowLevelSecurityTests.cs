// <copyright file="PgWireRowLevelSecurityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SharpCoreDB.Server.Core.Security;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #916 on the wire: CREATE POLICY / DROP POLICY / ALTER TABLE … ENABLE|DISABLE ROW LEVEL SECURITY through the
/// PostgreSQL endpoint, enforced by the server's discriminator-column policy engine — a session sees only its own
/// tenant's rows (<c>SET app.tenant</c>), a write to another tenant's row is refused with 42501, an unsupported
/// predicate is refused with a message naming what is supported, and the policy lives in the catalog (the master
/// database) so a fresh engine loads it back.
/// </summary>
public sealed class PgWireRowLevelSecurityTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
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
    public async Task CreatePolicy_IsAccepted_ForTheSupportedShape_AndRefusedWithAClearErrorOtherwise()
    {
        await using var connection = await OpenAsync();
        await SeedAsync(connection);
        await ExecAsync(connection, "CREATE TABLE rls_other (id INTEGER PRIMARY KEY, tenant_id TEXT)");

        await ExecAsync(connection, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");

        // The same name twice is a duplicate; another name on the same table names the one-policy limit.
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())"));
        Assert.Equal("42710", duplicate.SqlState);
        Assert.Contains("already exists", duplicate.MessageText);

        var second = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, "CREATE POLICY another ON rls_orders USING (tenant_id = current_tenant())"));
        Assert.Equal("42710", second.SqlState);
        Assert.Contains("one policy per table", second.MessageText);

        // A predicate outside the shape is refused, not accepted silently.
        var predicate = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, "CREATE POLICY bad ON rls_other USING (tenant_id = 5)"));
        Assert.Equal("0A000", predicate.SqlState);
        Assert.Contains("current_tenant()", predicate.MessageText);

        // A table or column the database does not have is named as such.
        var table = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, "CREATE POLICY p2 ON no_such_table USING (tenant_id = current_tenant())"));
        Assert.Equal("42P01", table.SqlState);
        var column = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync(connection, "CREATE POLICY p2 ON rls_other USING (nope = current_tenant())"));
        Assert.Equal("42703", column.SqlState);
    }

    [Fact]
    public async Task ASessionSeesOnlyItsOwnTenantsRows()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");

        await using var globex = await OpenAsync();
        await ExecAsync(acme, "SET app.tenant = 'acme'");
        await ExecAsync(globex, "SET app.tenant = 'globex'");

        Assert.Equal(new long[] { 1L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));
        Assert.Equal(new long[] { 2L }, await QueryIdsAsync(globex, "SELECT * FROM rls_orders ORDER BY id"));

        // The filter compares the row's discriminator column: a result without it has nothing to compare and is
        // filtered out entirely — fail-closed, and the documented boundary of the post-filter bridge.
        Assert.Empty(await QueryIdsAsync(acme, "SELECT id FROM rls_orders ORDER BY id"));
    }

    [Fact]
    public async Task AWritesToAnotherTenantsRows_AreRefused_AndItsOwnRowsPass()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        // An INSERT that does not carry this session's tenant is refused with 42501.
        var insert = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(acme, "INSERT INTO rls_orders VALUES (3, 'globex', 30)"));
        Assert.Equal("42501", insert.SqlState);

        // Its own row passes.
        await ExecAsync(acme, "INSERT INTO rls_orders VALUES (4, 'acme', 40)");

        // An UPDATE of another tenant's row is refused…
        var update = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(acme, "UPDATE rls_orders SET total = 99 WHERE id = 2"));
        Assert.Equal("42501", update.SqlState);

        // …and one restricted to its own tenant passes.
        await ExecAsync(acme, "UPDATE rls_orders SET total = 99 WHERE id = 1 AND tenant_id = 'acme'");
        Assert.Equal(new long[] { 1L, 4L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));
    }

    [Fact]
    public async Task ThePolicyLivesInTheCatalog_SoAFreshEngineLoadsItBack()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");

        // A second engine and repository over the same master database, as a restarted server builds them.
        var reloaded = new RowLevelPolicyEngine(NullLogger<RowLevelPolicyEngine>.Instance);
        var repository = new RowLevelPolicyRepository(
            _fixture.DatabaseRegistry!.GetDatabase("master")!,
            reloaded,
            NullLogger<RowLevelPolicyRepository>.Instance);
        await repository.InitializePolicySchemaAsync(Token);

        Assert.True(reloaded.HasEnforcedPolicy("testdb", "rls_orders"));
        var policy = Assert.Single(await repository.GetPoliciesAsync("testdb", Token));
        Assert.Equal("tenant_isolation", policy.PolicyName);
        Assert.Equal("tenant_id", policy.DiscriminatorColumn);

        List<Dictionary<string, object>> rows =
        [
            new(StringComparer.OrdinalIgnoreCase) { ["id"] = 1, ["tenant_id"] = "acme" },
            new(StringComparer.OrdinalIgnoreCase) { ["id"] = 2, ["tenant_id"] = "globex" },
        ];
        var visible = reloaded.FilterRows("testdb", "rls_orders", "acme", rows);
        Assert.Equal(1, Assert.Single(visible)["id"]);
    }

    [Theory]
    [InlineData("SELECT id, tenant_id FROM rls_orders -- pg_class")]
    [InlineData("SELECT id, tenant_id FROM rls_orders /* pg_catalog.pg_class */")]
    [InlineData("SELECT id, tenant_id FROM rls_orders WHERE 'pg_class' <> ''")]
    public async Task ACatalogNameInCommentOrStringLiteral_DoesNotBypassRowLevelPolicy(string sql)
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        var rows = await QueryIdTenantsAsync(acme, sql);

        Assert.Equal((1L, "acme"), Assert.Single(rows));
    }

    [Fact]
    public async Task ACatalogNameInStringLiteral_OverExtendedProtocol_DoesNotBypassRowLevelPolicy()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        await using var command = new NpgsqlCommand(
            "SELECT id, tenant_id FROM rls_orders WHERE @probe <> '' AND 'pg_class' <> ''",
            acme);
        command.Parameters.AddWithValue("probe", "x");
        var rows = await ReadIdTenantsAsync(command);

        Assert.Equal((1L, "acme"), Assert.Single(rows));
    }

    [Theory]
    [InlineData("SELECT r.id, r.tenant_id FROM rls_orders r JOIN pg_catalog.pg_namespace s ON s.nspname = 'public'")]
    [InlineData("SELECT r.id, r.tenant_id FROM rls_orders r, pg_catalog.pg_namespace s WHERE s.nspname = 'public'")]
    [InlineData("SELECT r.id, r.tenant_id FROM rls_orders r WHERE EXISTS (SELECT 1 FROM pg_catalog.pg_namespace s WHERE s.nspname = 'public')")]
    public async Task ACatalogQueryThatAlsoReadsAProtectedTable_IsRefused(string sql)
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        var simple = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(acme, sql));
        Assert.Equal("42501", simple.SqlState);
    }

    [Fact]
    public async Task ACatalogNameInComment_OverSimpleQueryProtocol_DoesNotBypassRowLevelPolicy()
    {
        await using var setup = await OpenAsync();
        await SeedAsync(setup);
        await ExecAsync(setup, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");

        var (dataRows, errorState) = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            _ = await QueryAsync(stream, "SET app.tenant = 'acme'", cancellationToken);
            var commented = await QueryAsync(
                stream,
                "SELECT id, tenant_id FROM rls_orders -- pg_class",
                cancellationToken);
            var joined = await QueryAsync(
                stream,
                "SELECT r.id, r.tenant_id FROM rls_orders r JOIN pg_catalog.pg_namespace s ON s.nspname = 'public'",
                cancellationToken);
            return (commented.Count(static m => m.Type == (byte)'D'), SqlState(joined));
        });

        Assert.Equal(1, dataRows);
        Assert.Equal("42501", errorState);
    }

    [Fact]
    public async Task AJoinFromAProtectedTableToACatalogTable_OverExtendedProtocol_IsRefused()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        await using var command = new NpgsqlCommand(
            "SELECT r.id, r.tenant_id FROM rls_orders r JOIN pg_catalog.pg_namespace s ON s.nspname = @schema",
            acme);
        command.Parameters.AddWithValue("schema", "public");
        var extended = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteReaderAsync(Token));
        Assert.Equal("42501", extended.SqlState);
    }

    [Fact]
    public async Task DropPolicy_EndsEnforcement_AndIfExistsIsQuietAboutAMissingOne()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");
        Assert.Equal(new long[] { 1L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));

        await ExecAsync(acme, "DROP POLICY tenant_isolation ON rls_orders");
        Assert.Equal(new long[] { 1L, 2L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));

        var missing = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(acme, "DROP POLICY tenant_isolation ON rls_orders"));
        Assert.Equal("42704", missing.SqlState);
        await ExecAsync(acme, "DROP POLICY IF EXISTS tenant_isolation ON rls_orders");
    }

    [Fact]
    public async Task AlterTable_SwitchesThePolicyOffAndOn()
    {
        await using var acme = await OpenAsync();
        await SeedAsync(acme);
        await ExecAsync(acme, "CREATE POLICY tenant_isolation ON rls_orders USING (tenant_id = current_tenant())");
        await ExecAsync(acme, "SET app.tenant = 'acme'");

        await ExecAsync(acme, "ALTER TABLE rls_orders DISABLE ROW LEVEL SECURITY");
        Assert.Equal(new long[] { 1L, 2L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));

        await ExecAsync(acme, "ALTER TABLE rls_orders ENABLE ROW LEVEL SECURITY");
        Assert.Equal(new long[] { 1L }, await QueryIdsAsync(acme, "SELECT * FROM rls_orders ORDER BY id"));

        // A table with no policy: ENABLE says what to do, DISABLE is a no-op.
        await ExecAsync(acme, "CREATE TABLE rls_plain (id INTEGER PRIMARY KEY)");
        var enable = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(acme, "ALTER TABLE rls_plain ENABLE ROW LEVEL SECURITY"));
        Assert.Equal("0A000", enable.SqlState);
        Assert.Contains("CREATE POLICY", enable.MessageText);
        await ExecAsync(acme, "ALTER TABLE rls_plain DISABLE ROW LEVEL SECURITY");
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<List<long>> QueryIdsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var ids = new List<long>();
        while (await reader.ReadAsync(Token))
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return ids;
    }

    private static Task<List<(long Id, string? Tenant)>> QueryIdTenantsAsync(NpgsqlConnection connection, string sql)
        => ReadIdTenantsAsync(new NpgsqlCommand(sql, connection));

    private static async Task<List<(long Id, string? Tenant)>> ReadIdTenantsAsync(NpgsqlCommand command)
    {
        await using (command)
        await using (var reader = await command.ExecuteReaderAsync(Token))
        {
            var rows = new List<(long, string?)>();
            while (await reader.ReadAsync(Token))
            {
                rows.Add((
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    reader.IsDBNull(1) ? null : reader.GetString(1)));
            }

            return rows;
        }
    }

    private static string? SqlState(List<BackendMessage> messages)
    {
        var error = messages.FirstOrDefault(static m => m.Type == (byte)'E');
        return error.Payload is null
            ? null
            : Encoding.UTF8.GetString(error.Payload).Split('\0').FirstOrDefault(static f => f.StartsWith('C'))?[1..];
    }

    /// <summary>Seeds the shared table with one row per tenant, before any policy exists.</summary>
    private static async Task SeedAsync(NpgsqlConnection connection)
    {
        await ExecAsync(connection, "CREATE TABLE rls_orders (id INTEGER PRIMARY KEY, tenant_id TEXT, total INTEGER)");
        await ExecAsync(connection, "INSERT INTO rls_orders VALUES (1, 'acme', 10)");
        await ExecAsync(connection, "INSERT INTO rls_orders VALUES (2, 'globex', 20)");
    }
}
