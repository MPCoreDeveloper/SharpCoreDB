// <copyright file="PgWireAuthorizationReaderTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;
using static SharpCoreDB.Server.IntegrationTests.PgWireAuthorizationTestSupport;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Reader role authorization over the PostgreSQL-wire simple and extended paths.</summary>
public sealed class PgWireAuthorizationReaderTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Theory]
    [InlineData("INSERT INTO auth_notes VALUES (3, 'acme', 30)")]
    [InlineData("UPDATE auth_notes SET value = 999 WHERE id = 1")]
    [InlineData("DELETE FROM auth_notes WHERE id = 1")]
    public async Task Reader_SimpleDml_DeniedWith42501AndRowsUnchanged(string sql)
    {
        await SeedTableAsync(_fixture);

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(stream, sql, token));
        });

        Assert.Equal("42501", state);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
        Assert.Equal("10", await ScalarAsync(_fixture, "SELECT value FROM auth_notes WHERE id = 1"));
    }

    [Theory]
    [InlineData("INSERT INTO auth_notes VALUES (3, 'acme', 30)")]
    [InlineData("UPDATE auth_notes SET value = 999 WHERE id = 1")]
    [InlineData("DELETE FROM auth_notes WHERE id = 1")]
    public async Task Reader_ExtendedDml_DeniedWith42501AndRowsUnchanged(string sql)
    {
        await SeedTableAsync(_fixture);

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await ExtendedAsync(stream, sql, token));
        });

        Assert.Equal("42501", state);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
        Assert.Equal("10", await ScalarAsync(_fixture, "SELECT value FROM auth_notes WHERE id = 1"));
    }

    [Fact]
    public async Task Reader_Ddl_SimpleAndExtended_DeniedWithoutSchemaChange()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var simple = SqlState(await SimpleAsync(stream, "CREATE TABLE forbidden_simple (id INTEGER)", token));
            var extended = SqlState(await ExtendedAsync(stream, "CREATE TABLE forbidden_extended (id INTEGER)", token));
            var alter = SqlState(await SimpleAsync(stream, "ALTER TABLE auth_notes ADD COLUMN extra INTEGER", token));
            var drop = SqlState(await SimpleAsync(stream, "DROP TABLE auth_notes", token));
            var truncate = SqlState(await SimpleAsync(stream, "TRUNCATE auth_notes", token));
            return (simple, extended, alter, drop, truncate);
        });

        Assert.Equal(("42501", "42501", "42501", "42501", "42501"), states);
        var db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        Assert.False(db.TryGetTable("forbidden_simple", out _));
        Assert.False(db.TryGetTable("forbidden_extended", out _));
        Assert.True(db.TryGetTable("auth_notes", out _));
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task Reader_SequenceFunctions_SimpleAndExtended_DeniedWithoutSequenceChange()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var next = SqlState(await SimpleAsync(stream, "SELECT nextval('auth_seq')", token));
            var set = SqlState(await ExtendedAsync(stream, "SELECT setval('auth_seq', 99, false)", token));
            return (next, set);
        });

        Assert.Equal(("42501", "42501"), states);
        Assert.Equal("1", await NextSequenceValueAsync(_fixture, "auth_seq"));
    }

    [Fact]
    public async Task Reader_SequenceDescribe_DeniedBeforeSequenceAdvance()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var messages = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return await SendAsync(
                stream,
                token,
                ParsePacket(string.Empty, "SELECT nextval('auth_seq')"),
                BindPacket(string.Empty, string.Empty),
                DescribePacket('P', string.Empty),
                SyncPacket());
        });

        Assert.Equal("42501", SqlState(messages));
        Assert.Equal("1", await NextSequenceValueAsync(_fixture, "auth_seq"));
    }

    [Fact]
    public async Task Reader_RowLocking_SimpleAndExtended_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var simple = SqlState(await SimpleAsync(stream, "SELECT id FROM auth_notes FOR UPDATE", token));
            var extended = SqlState(await ExtendedAsync(stream, "SELECT id FROM auth_notes FOR UPDATE SKIP LOCKED", token));
            return (simple, extended);
        });

        Assert.Equal(("42501", "42501"), states);
    }

    [Fact]
    public async Task Reader_PolicyAdministration_DeniedWithoutPolicyChange()
    {
        await SeedTableAsync(_fixture);

        var create = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(
                stream,
                "CREATE POLICY tenant_isolation ON auth_notes USING (tenant_id = current_tenant())",
                token));
        });
        Assert.Equal("42501", create);
        Assert.Empty(await _fixture.PolicyRepository!.GetPoliciesAsync("testdb", CancellationToken.None));

        var admin = await AdminSimpleAsync(
            _fixture,
            "CREATE POLICY tenant_isolation ON auth_notes USING (tenant_id = current_tenant())",
            CancellationToken.None);
        Assert.Null(SqlState(admin));

        var drop = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(stream, "DROP POLICY tenant_isolation ON auth_notes", token));
        });
        Assert.Equal("42501", drop);
        Assert.Single(await _fixture.PolicyRepository.GetPoliciesAsync("testdb", CancellationToken.None));

        var disable = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(stream, "ALTER TABLE auth_notes DISABLE ROW LEVEL SECURITY", token));
        });
        Assert.Equal("42501", disable);
        Assert.True(_fixture.PolicyEngine!.HasEnforcedPolicy("testdb", "auth_notes"));
    }

    [Fact]
    public async Task Reader_ReadWriteTransactionThenUpdate_DeniedWithoutDataChange()
    {
        await SeedTableAsync(_fixture);

        var result = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var begin = await SimpleAsync(stream, "BEGIN READ WRITE", token);
            var update = await SimpleAsync(stream, "UPDATE auth_notes SET value = 999 WHERE id = 1", token);
            var next = await SimpleAsync(stream, "SELECT 1", token);
            var rollback = await SimpleAsync(stream, "ROLLBACK", token);
            return (Status(begin), SqlState(update), Status(update), SqlState(next), Status(rollback));
        });

        Assert.Equal('T', result.Item1);
        Assert.Equal("42501", result.Item2);
        Assert.Equal('E', result.Item3);
        Assert.Equal("25P02", result.Item4);
        Assert.Equal('I', result.Item5);
        Assert.Equal("10", await ScalarAsync(_fixture, "SELECT value FROM auth_notes WHERE id = 1"));
    }

    [Fact]
    public async Task Reader_SimpleBatchWithDeniedStatement_LeavesNoDataChange()
    {
        await SeedTableAsync(_fixture);

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return SqlState(await SimpleAsync(
                stream,
                "SELECT 1; UPDATE auth_notes SET value = 999 WHERE id = 1",
                token));
        });

        Assert.Equal("42501", state);
        Assert.Equal("10", await ScalarAsync(_fixture, "SELECT value FROM auth_notes WHERE id = 1"));
    }

    [Fact]
    public async Task Reader_PlainSelect_SimpleAndExtended_Allowed()
    {
        await SeedTableAsync(_fixture);

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var simple = await SimpleAsync(stream, "SELECT value FROM auth_notes WHERE id = 1", token);
            var extended = await ExtendedAsync(stream, "SELECT value FROM auth_notes WHERE id = 2", token);
            return (SqlState(simple), Status(simple), SqlState(extended), Status(extended), simple.Count(static m => m.Type == (byte)'D'), extended.Count(static m => m.Type == (byte)'D'));
        });

        Assert.Equal((null, 'I', null, 'I', 1, 1), states);
    }

    [Fact]
    public async Task Reader_CatalogQueryReadingProtectedTable_DeniedWith42501()
    {
        await SeedTableAsync(_fixture);
        var create = await AdminSimpleAsync(
            _fixture,
            "CREATE POLICY tenant_isolation ON auth_notes USING (tenant_id = current_tenant())",
            CancellationToken.None);
        Assert.Null(SqlState(create));

        var state = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            _ = await SimpleAsync(stream, "SET app.tenant = 'acme'", token);
            return SqlState(await SimpleAsync(
                stream,
                "SELECT r.id FROM auth_notes r JOIN pg_catalog.pg_namespace s ON s.nspname = 'public'",
                token));
        });

        Assert.Equal("42501", state);
    }

    [Fact]
    public async Task Reader_CommentOrLiteralMentioningWriteKeyword_RemainsReadOnly()
    {
        await SeedTableAsync(_fixture);

        var messages = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            return await SimpleAsync(
                stream,
                "SELECT value FROM auth_notes WHERE id = 1 /* UPDATE auth_notes SET value = 999 */ -- nextval('auth_seq')",
                token);
        });

        Assert.Null(SqlState(messages));
        Assert.Single(messages.Where(static m => m.Type == (byte)'D'));
    }
}
