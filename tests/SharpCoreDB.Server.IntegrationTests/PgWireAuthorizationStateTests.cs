// <copyright file="PgWireAuthorizationStateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;
using static SharpCoreDB.Server.IntegrationTests.PgWireAuthorizationTestSupport;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>State and concurrency preservation probes for denied PostgreSQL-wire operations.</summary>
public sealed class PgWireAuthorizationStateTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task DeniedWriterDdlInTransaction_MarksFailedAndRollsBackEarlierInsert()
    {
        await SeedTableAsync(_fixture);

        var result = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "writer", password: WriterPassword);
            var begin = await SimpleAsync(stream, "BEGIN", token);
            var insert = await SimpleAsync(stream, "INSERT INTO auth_notes VALUES (3, 'acme', 30)", token);
            var denied = await SimpleAsync(stream, "CREATE TABLE writer_tx_forbidden (id INTEGER)", token);
            var rollback = await SimpleAsync(stream, "ROLLBACK", token);
            return (Status(begin), SqlState(insert), SqlState(denied), Status(denied), Status(rollback));
        });

        Assert.Equal('T', result.Item1);
        Assert.Null(result.Item2);
        Assert.Equal("42501", result.Item3);
        Assert.Equal('E', result.Item4);
        Assert.Equal('I', result.Item5);
        Assert.Equal(2, await CountRowsAsync(_fixture, "auth_notes"));
    }

    [Fact]
    public async Task DeniedReaderRowLock_DoesNotBlockAnotherSessionsNowaitLock()
    {
        var fixture = new TestServerFixture { ConcurrencyMode = ConcurrencyMode.MultiWriter };
        await fixture.InitializeAsync();
        try
        {
            await SeedTableAsync(fixture);
            var result = await ConverseAsync(fixture, async (readerStream, token) =>
            {
                await StartAsync(readerStream, token, user: "reader", password: ReaderPassword);
                var begin = await SimpleAsync(readerStream, "BEGIN", token);
                var denied = await SimpleAsync(readerStream, "SELECT id FROM auth_notes FOR UPDATE", token);

                var writerResult = await ConverseAsync(fixture, async (writerStream, writerToken) =>
                {
                    await StartAsync(writerStream, writerToken, user: "writer", password: WriterPassword);
                    var writerBegin = await SimpleAsync(writerStream, "BEGIN", writerToken);
                    var lockMessages = await SimpleAsync(writerStream, "SELECT id FROM auth_notes FOR UPDATE NOWAIT", writerToken);
                    var writerRollback = await SimpleAsync(writerStream, "ROLLBACK", writerToken);
                    return (Status(writerBegin), SqlState(lockMessages), Status(writerRollback));
                });

                var readerRollback = await SimpleAsync(readerStream, "ROLLBACK", token);
                return (Status(begin), SqlState(denied), Status(denied), writerResult, Status(readerRollback));
            });

            Assert.Equal('T', result.Item1);
            Assert.Equal("42501", result.Item2);
            Assert.Equal('E', result.Item3);
            Assert.Equal(('T', (string?)null, 'I'), result.Item4);
            Assert.Equal('I', result.Item5);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeniedReaderPolicyAndSequenceChanges_RemainUnchangedAfterRollbackAndNewSession()
    {
        await SeedTableAsync(_fixture);
        await _fixture.ExecuteSetupSqlAsync("CREATE SEQUENCE auth_seq START WITH 1");

        var states = await ConverseAsync(_fixture, async (stream, token) =>
        {
            await StartAsync(stream, token, user: "reader", password: ReaderPassword);
            var begin = await SimpleAsync(stream, "BEGIN", token);
            var sequence = await SimpleAsync(stream, "SELECT nextval('auth_seq')", token);
            var rollback = await SimpleAsync(stream, "ROLLBACK", token);
            var second = await SimpleAsync(stream, "SELECT nextval('auth_seq')", token);
            return (Status(begin), SqlState(sequence), Status(rollback), SqlState(second));
        });

        Assert.Equal(('T', "42501", 'I', "42501"), states);
        Assert.Equal("1", await NextSequenceValueAsync(_fixture, "auth_seq"));
        Assert.Empty(await _fixture.PolicyRepository!.GetPoliciesAsync("testdb", CancellationToken.None));
    }
}
