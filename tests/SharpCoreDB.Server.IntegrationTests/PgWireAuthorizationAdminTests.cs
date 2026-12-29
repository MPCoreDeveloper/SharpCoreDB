// <copyright file="PgWireAuthorizationAdminTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;
using static SharpCoreDB.Server.IntegrationTests.PgWireAuthorizationTestSupport;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Admin access, metadata and authorization edge cases over the PostgreSQL-wire endpoint.</summary>
public sealed class PgWireAuthorizationAdminTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task Admin_ConfiguredOperations_Allowed()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token);
            var insert = await ExtendedAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token);
            var create = await SimpleAsync(stream, "CREATE TABLE admin_created (id INTEGER)", token);
            var sequence = await ExtendedAsync(stream, "SELECT nextval('auth_seq')", token);
            var policy = await SimpleAsync(
                stream,
                "CREATE POLICY admin_policy ON auth_notes USING (tenant_id = current_tenant())",
                token);
            var dropPolicy = await ExtendedAsync(stream, "DROP POLICY admin_policy ON auth_notes", token);
            return (SqlState(insert), SqlState(create), SqlState(sequence), SqlState(policy), SqlState(dropPolicy));
        });

        Assert.Equal(((string?)null, (string?)null, (string?)null, (string?)null, (string?)null), states);
        Assert.Equal(3, await CountRowsAsync(_fixture, "auth_notes"));
        Assert.True(_fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database.TryGetTable("admin_created", out _));
    }

    [Fact]
    public async Task Admin_PolicyAdministration_Allowed()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token);
            var create = await SimpleAsync(
                stream,
                "CREATE POLICY admin_policy ON auth_notes USING (tenant_id = current_tenant())",
                token);
            var disable = await ExtendedAsync(stream, "ALTER TABLE auth_notes DISABLE ROW LEVEL SECURITY", token);
            var enable = await SimpleAsync(stream, "ALTER TABLE auth_notes ENABLE ROW LEVEL SECURITY", token);
            var drop = await ExtendedAsync(stream, "DROP POLICY admin_policy ON auth_notes", token);
            return (SqlState(create), SqlState(disable), SqlState(enable), SqlState(drop));
        });

        Assert.Equal(((string?)null, (string?)null, (string?)null, (string?)null), states);
    }

    [Theory]
    [InlineData("admin", AdminPassword, "on")]
    [InlineData("writer", WriterPassword, "off")]
    [InlineData("reader", ReaderPassword, "off")]
    public async Task Session_StartupMetadata_ReportsRoleSuperuserStatus(string user, string password, string expected)
    {
        var startup = await ConverseAsync(_fixture, async (stream, token) =>
            await StartAsync(stream, token, user: user, password: password));

        var parameters = ParameterStatuses(startup);
        Assert.Equal(expected, parameters["is_superuser"]);
        Assert.Equal(user, parameters["session_authorization"]);
    }

    [Theory]
    [InlineData("admin", AdminPassword, "on")]
    [InlineData("writer", WriterPassword, "off")]
    [InlineData("reader", ReaderPassword, "off")]
    public async Task ShowSuperuser_MatchesAuthenticatedRole(string user, string password, string expected)
    {
        var value = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: user, password: password);
            return SingleTextCell(await SimpleAsync(stream, "SHOW is_superuser", token));
        });

        Assert.Equal(expected, value);
    }
}
