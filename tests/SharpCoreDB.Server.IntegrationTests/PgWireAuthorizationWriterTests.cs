// <copyright file="PgWireAuthorizationWriterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;
using static SharpCoreDB.Server.IntegrationTests.PgWireAuthorizationTestSupport;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Writer role boundaries over the PostgreSQL-wire simple and extended paths.</summary>
public sealed class PgWireAuthorizationWriterTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task Writer_Dml_SimpleAndExtended_Allowed()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var insert = await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token);
            var update = await ExtendedAsync(stream, "UPDATE auth_notes SET value = 11 WHERE id = 1", token);
            var delete = await SimpleAsync(stream, "DELETE FROM auth_notes WHERE id = 2", token);
            return (SqlState(insert), SqlState(update), SqlState(delete));
        });

        Assert.Equal(((string?)null, (string?)null, (string?)null), states);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
        Assert.Equal("11", await ScalarAsync(_fixture, "SELECT value FROM auth_notes WHERE id = 1"));
    }

    [Fact]
    public async Task Writer_SequenceFunctions_SimpleAndExtended_Allowed()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var next = await SimpleAsync(stream, "SELECT nextval('auth_seq')", token);
            var set = await ExtendedAsync(stream, "SELECT setval('auth_seq', 10, false)", token);
            return (SqlState(next), SqlState(set));
        });

        Assert.Equal(((string?)null, (string?)null), states);
        Assert.Equal("10", await NextSequenceValueAsync(_fixture, "auth_seq"));
    }

    [Fact]
    public async Task Writer_Ddl_SimpleAndExtended_DeniedWithoutSchemaChange()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var createSimple = SqlState(await SimpleAsync(stream, "CREATE TABLE writer_forbidden (id INTEGER)", token));
            var createExtended = SqlState(await ExtendedAsync(stream, "CREATE TABLE writer_extended_forbidden (id INTEGER)", token));
            var alter = SqlState(await ExtendedAsync(stream, "ALTER TABLE auth_notes ADD COLUMN extra INTEGER", token));
            var drop = SqlState(await SimpleAsync(stream, "DROP TABLE auth_notes", token));
            var truncate = SqlState(await SimpleAsync(stream, "TRUNCATE auth_notes", token));
            return (createSimple, createExtended, alter, drop, truncate);
        });

        Assert.Equal(("42501", "42501", "42501", "42501", "42501"), states);
        var db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        Assert.False(db.TryGetTable("writer_forbidden", out _));
        Assert.False(db.TryGetTable("writer_extended_forbidden", out _));
        Assert.True(db.TryGetTable("auth_notes", out _));
    }

    [Fact]
    public async Task Writer_AdminOperations_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var policy = SqlState(await SimpleAsync(
                stream,
                "CREATE POLICY writer_policy ON auth_notes USING (tenant_id = current_tenant())",
                token));
            var policyExtended = SqlState(await ExtendedAsync(
                stream,
                "DROP POLICY writer_policy ON auth_notes",
                token));
            var catalog = SqlState(await SimpleAsync(stream, "SELECT * FROM pg_catalog.pg_authid", token));
            return (policy, policyExtended, catalog);
        });

        Assert.Equal(("42501", "42501", "42501"), states);
        Assert.Empty(await _fixture.PolicyRepository!.GetPoliciesAsync("testdb", CancellationToken.None));
    }

    [Fact]
    public async Task Writer_SimpleBatchWithDeniedDdl_LeavesSequenceAndSchemaUnchanged()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            return SqlState(await SimpleAsync(
                stream,
                "SELECT nextval('auth_seq'); CREATE TABLE writer_forbidden (id INTEGER)",
                token));
        });

        Assert.Equal("42501", state);
        Assert.Equal("1", await NextSequenceValueAsync(_fixture, "auth_seq"));
        Assert.False(_fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database.TryGetTable("writer_forbidden", out _));
    }

    [Fact]
    public async Task Writer_RowLockingSelect_AllowedWithWriteRole()
    {
        await SeedTableAsync(_fixture);

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            return SqlState(await SimpleAsync(stream, "SELECT id FROM auth_notes FOR UPDATE NOWAIT", token));
        });

        Assert.Null(state);
    }
}
