// <copyright file="PgWireSqlStateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Grpc.Core;
using Npgsql;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #980 on the wire: the PostgreSQL handler mapped only the busy/locked/conflict exceptions and answered every
/// other statement failure with <c>42601</c> (syntax error) — a duplicate key, a NOT NULL, CHECK or foreign-key
/// violation and a missing table all looked like a typo to the client. The seven reference rows of the acceptance table
/// are PostgreSQL 18's answers, checked through Npgsql against the in-process server on both storage layouts; the
/// extended protocol and a statement failing inside an explicit transaction ride along.
/// </summary>
public sealed class PgWireSqlStateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task ExecAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Runs the setup, executes the statement expecting a PostgresException, and returns its SQLSTATE.</summary>
    private static async Task<string> SqlStateForAsync(string storageMode, string[] setup, string statement)
    {
        var fixture = new TestServerFixture { StorageMode = storageMode };
        await fixture.InitializeAsync();
        try
        {
            await using var server = new NpgsqlLoopbackServer(fixture);
            await using var connection = new NpgsqlConnection(server.ConnectionString);
            await connection.OpenAsync(Token);
            foreach (var sql in setup)
            {
                await ExecAsync(connection, sql);
            }

            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, statement));
            return error.SqlState;
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // Reference row 1: INSERT a duplicate primary key — 23505.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_DuplicatePrimaryKey_Reports23505(string storageMode)
    {
        Assert.Equal(PgSqlState.UniqueViolation, await SqlStateForAsync(
            storageMode,
            ["CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT)", "INSERT INTO p (id, v) VALUES (1, 'a')"],
            "INSERT INTO p (id, v) VALUES (1, 'b')"));
    }

    // Reference row 2: INSERT a duplicate unique key — 23505.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_DuplicateUniqueKey_Reports23505(string storageMode)
    {
        Assert.Equal(PgSqlState.UniqueViolation, await SqlStateForAsync(
            storageMode,
            [
                "CREATE TABLE u (id INTEGER PRIMARY KEY, e TEXT)",
                "CREATE UNIQUE INDEX ux_u_e ON u (e)",
                "INSERT INTO u (id, e) VALUES (1, 'a')",
            ],
            "INSERT INTO u (id, e) VALUES (2, 'a')"));
    }

    // Reference row 3: INSERT NULL into a NOT NULL column — 23502.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_NullIntoNotNull_Reports23502(string storageMode)
    {
        Assert.Equal(PgSqlState.NotNullViolation, await SqlStateForAsync(
            storageMode,
            ["CREATE TABLE nn (id INTEGER PRIMARY KEY, v TEXT NOT NULL)"],
            "INSERT INTO nn (id, v) VALUES (1, NULL)"));
    }

    // Reference row 4: INSERT violating a CHECK — 23514.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_CheckViolation_Reports23514(string storageMode)
    {
        Assert.Equal(PgSqlState.CheckViolation, await SqlStateForAsync(
            storageMode,
            ["CREATE TABLE ck (id INTEGER PRIMARY KEY, n INTEGER CHECK (n > 0))"],
            "INSERT INTO ck (id, n) VALUES (1, -1)"));
    }

    // Reference row 5: INSERT violating a foreign key — 23503.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_ForeignKeyViolation_Reports23503(string storageMode)
    {
        Assert.Equal(PgSqlState.ForeignKeyViolation, await SqlStateForAsync(
            storageMode,
            [
                "CREATE TABLE parent (id INTEGER PRIMARY KEY)",
                "CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES parent(id))",
            ],
            "INSERT INTO child (id, pid) VALUES (1, 99)"));
    }

    // Reference row 6: SELECT from a table that does not exist — 42P01.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Select_MissingTable_Reports42P01(string storageMode)
    {
        Assert.Equal(PgSqlState.UndefinedTable, await SqlStateForAsync(storageMode, [], "SELECT * FROM no_such_table"));
    }

    // Reference row 7: a genuine syntax error — 42601.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Select_SyntaxError_Reports42601(string storageMode)
    {
        Assert.Equal(PgSqlState.SyntaxError, await SqlStateForAsync(storageMode, [], "SELECT * FROM"));
    }

    // The extended query protocol (Parse/Bind/Execute through Npgsql's bound parameters) reports the same code.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task Insert_DuplicatePrimaryKey_ThroughBoundParameters_Reports23505(string storageMode)
    {
        var fixture = new TestServerFixture { StorageMode = storageMode };
        await fixture.InitializeAsync();
        try
        {
            await using var server = new NpgsqlLoopbackServer(fixture);
            await using var connection = new NpgsqlConnection(server.ConnectionString);
            await connection.OpenAsync(Token);
            await ExecAsync(connection, "CREATE TABLE pp (id INTEGER PRIMARY KEY, v TEXT)");
            await ExecAsync(connection, "INSERT INTO pp (id, v) VALUES (1, 'a')");

            await using var command = new NpgsqlCommand("INSERT INTO pp (id, v) VALUES (@id, @v)", connection);
            command.Parameters.Add(new NpgsqlParameter("id", 1));
            command.Parameters.Add(new NpgsqlParameter("v", "b"));
            var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Token));

            Assert.Equal(PgSqlState.UniqueViolation, error.SqlState);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // The gRPC sibling keeps its own status codes: a constraint failure is still an RpcException with the engine's
    // message, so the two endpoints stay consistent (the pgwire mapping changed, the gRPC one did not move).
    [Fact]
    public async Task DuplicateKey_ThroughGrpc_StaysAnRpcExceptionWithTheConstraintMessage()
    {
        var fixture = new TestServerFixture();
        await fixture.InitializeAsync();
        try
        {
            var service = fixture.CreateDatabaseService();
            var sessionId = fixture.TestSessionId!;
            await service.ExecuteNonQuery(
                new NonQueryRequest { SessionId = sessionId, Sql = "CREATE TABLE gt (id INTEGER PRIMARY KEY)" },
                TestServerCallContext.Create());
            await service.ExecuteNonQuery(
                new NonQueryRequest { SessionId = sessionId, Sql = "INSERT INTO gt (id) VALUES (1)" },
                TestServerCallContext.Create());

            var error = await Assert.ThrowsAsync<RpcException>(() => service.ExecuteNonQuery(
                new NonQueryRequest { SessionId = sessionId, Sql = "INSERT INTO gt (id) VALUES (1)" },
                TestServerCallContext.Create()));

            Assert.Equal(StatusCode.Internal, error.StatusCode);
            Assert.Contains("UNIQUE constraint failed", error.Status.Detail, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // A statement failing inside an explicit transaction reports its constraint code; the block rolls back and the
    // session stays usable afterwards.
    [Theory]
    [InlineData("Directory")]
    [InlineData("SingleFile")]
    public async Task FailedStatement_InAnExplicitTransaction_ReportsTheCode_AndTheSessionStaysUsable(string storageMode)
    {
        var fixture = new TestServerFixture { StorageMode = storageMode };
        await fixture.InitializeAsync();
        try
        {
            await using var server = new NpgsqlLoopbackServer(fixture);
            await using var connection = new NpgsqlConnection(server.ConnectionString);
            await connection.OpenAsync(Token);
            await ExecAsync(connection, "CREATE TABLE tt (id INTEGER PRIMARY KEY, v TEXT)");
            await ExecAsync(connection, "INSERT INTO tt (id, v) VALUES (1, 'a')");

            await ExecAsync(connection, "BEGIN");
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, "INSERT INTO tt (id, v) VALUES (1, 'b')"));
            Assert.Equal(PgSqlState.UniqueViolation, error.SqlState);

            await ExecAsync(connection, "ROLLBACK");
            await ExecAsync(connection, "INSERT INTO tt (id, v) VALUES (2, 'c')");

            await using var count = new NpgsqlCommand("SELECT COUNT(*) FROM tt", connection);
            Assert.Equal(2L, Convert.ToInt64(await count.ExecuteScalarAsync(Token)));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
