// <copyright file="PgWireAuthorizationGrantTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using SharpCoreDB.Server.Core.Security;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;
using static SharpCoreDB.Server.IntegrationTests.PgWireAuthorizationTestSupport;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Database-grant, tenant-scope and mid-session revocation tests for PostgreSQL-wire authorization.</summary>
public sealed class PgWireAuthorizationGrantTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GrantWithoutSelect_Select_SimpleExtendedAndCatalog_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "reader", DatabasePermission.Connect, cancellationToken: CancellationToken.None);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var simple = SqlState(await SimpleAsync(stream, "SELECT value FROM auth_notes WHERE id = 1", token));
            var extended = SqlState(await ExtendedAsync(stream, "SELECT value FROM auth_notes WHERE id = 1", token));
            var catalog = SqlState(await SimpleAsync(stream, "SELECT relname FROM pg_catalog.pg_class", token));
            return (simple, extended, catalog);
        });

        Assert.Equal(("42501", "42501", "42501"), states);
    }

    [Fact]
    public async Task WriterWithSelectOnlyGrant_Insert_SimpleAndExtended_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "writer",
            DatabasePermission.Connect | DatabasePermission.Select,
            cancellationToken: CancellationToken.None);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var read = await SimpleAsync(stream, "SELECT value FROM auth_notes WHERE id = 1", token);
            var insert = SqlState(await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token));
            var insertExtended = SqlState(await ExtendedAsync(stream, "INSERT INTO auth_notes VALUES (4, 'acme', 40)", token));
            return (SqlState(read), insert, insertExtended);
        });

        Assert.Equal(((string?)null, "42501", "42501"), states);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task GrantlessRoleGovernedUser_RetainsRoleAccess()
    {
        await SeedTableAsync(_fixture);

        var readerAllowed = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(stream, "SELECT value FROM auth_notes WHERE id = 1", token));
        });
        var writerAllowed = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            return SqlState(await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token));
        });

        Assert.Null(readerAllowed);
        Assert.Null(writerAllowed);
        Assert.Equal(3, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task TenantScopedGrantForOtherTenant_Connect_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "other-tenant", "testdb", "reader", DatabasePermission.Connect,
            cancellationToken: CancellationToken.None);

        var error = await ConverseAsync(_fixture, async (stream, token) =>
        {
            var response = await StartScramExpectingErrorAsync(
                stream, "reader", "testdb", ReaderPassword, token);
            return ErrorFields(response);
        });

        Assert.Equal("42501", error["C"]);
    }

    [Fact]
    public async Task AdminWithConnectOnlyGrant_Insert_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "admin", DatabasePermission.Connect,
            cancellationToken: CancellationToken.None);

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token);
            return SqlState(await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token));
        });

        Assert.Equal("42501", state);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task AdminWithAdminGrant_ConfiguredOperations_Allowed()
    {
        await SeedTableAsync(_fixture);
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "admin",
            DatabasePermission.Connect | DatabasePermission.Admin,
            cancellationToken: CancellationToken.None);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token);
            var insert = SqlState(await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token));
            var create = SqlState(await ExtendedAsync(stream, "CREATE TABLE admin_grant_created (id INTEGER)", token));
            return (insert, create);
        });

        Assert.Equal(((string?)null, (string?)null), states);
        Assert.Equal(3, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task RevokedExecuteGrant_MidSessionDescribeAndExecute_DeniedWithoutSequenceAdvance()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");
        var allowedGrant = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "writer",
            DatabasePermission.Connect | DatabasePermission.Select | DatabasePermission.Execute,
            cancellationToken: CancellationToken.None);
        _ = await _fixture.GrantsRepository.GrantPermissionAsync(
            "default", "testdb", "writer",
            DatabasePermission.Connect | DatabasePermission.Select,
            cancellationToken: CancellationToken.None);

        var result = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var parse = await SendAsync(
                stream,
                token,
                ParsePacket(string.Empty, "SELECT nextval('auth_seq')"),
                SyncPacket());
            await _fixture.GrantsRepository.RevokeGrantAsync(allowedGrant.GrantId, CancellationToken.None);
            var describe = await SendAsync(
                stream,
                token,
                BindPacket(string.Empty, string.Empty),
                DescribePacket('P', string.Empty),
                SyncPacket());
            var execute = await SendAsync(
                stream,
                token,
                ExecutePacket(string.Empty),
                SyncPacket());
            return (SqlState(parse), SqlState(describe), SqlState(execute));
        });

        Assert.Equal(((string?)null, "42501", "42501"), result);
        Assert.Equal("1", await NextSequenceValueAsync(_fixture, "auth_seq"));
    }

    [Fact]
    public async Task RevokedUpdateGrant_MidSessionDescribe_DoesNotAcquireRowLock()
    {
        await SeedTableAsync(_fixture);
        var allowedGrant = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "testdb", "writer",
            DatabasePermission.Connect | DatabasePermission.Select | DatabasePermission.Update,
            cancellationToken: CancellationToken.None);
        _ = await _fixture.GrantsRepository.GrantPermissionAsync(
            "default", "testdb", "writer",
            DatabasePermission.Connect | DatabasePermission.Select,
            cancellationToken: CancellationToken.None);

        var result = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var parse = await SendAsync(
                stream,
                token,
                ParsePacket(string.Empty, "SELECT id FROM auth_notes FOR UPDATE"),
                SyncPacket());
            await _fixture.GrantsRepository.RevokeGrantAsync(allowedGrant.GrantId, CancellationToken.None);
            var describe = await SendAsync(
                stream,
                token,
                BindPacket(string.Empty, string.Empty),
                DescribePacket('P', string.Empty),
                SyncPacket());
            var execute = await SendAsync(
                stream,
                token,
                ExecutePacket(string.Empty),
                SyncPacket());
            return (SqlState(parse), SqlState(describe), SqlState(execute));
        });

        Assert.Equal(((string?)null, "42501", "42501"), result);
    }

    private static Dictionary<string, string> ErrorFields(BackendMessage message)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = Encoding.UTF8.GetString(message.Payload);
        foreach (var field in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (field.Length >= 2)
            {
                fields[field[..1]] = field[1..];
            }
        }

        return fields;
    }
}
