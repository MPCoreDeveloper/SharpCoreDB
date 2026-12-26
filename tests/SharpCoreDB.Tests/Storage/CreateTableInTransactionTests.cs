// <copyright file="CreateTableInTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #969 (outside review of 26 December 2026, appendix E.10 — spec 017): on the single-file layout a
/// <c>CREATE TABLE</c> inside a transaction made <c>COMMIT</c> and <c>ROLLBACK</c> fail with
/// "Table u is not in a transaction"; the connection stayed inside the transaction and later writes, which reported
/// success, were gone after a reopen (sum 10 instead of 27 on the published 2.3.21). The value has to be read after
/// reopening — the open connection shows the right one.
/// </summary>
public sealed class CreateTableInTransactionTests : IDisposable
{
    private const string Password = "ddl-in-transaction-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ddl_in_tx_{Guid.NewGuid():N}");

    public CreateTableInTransactionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "ddl.scdb") : Path.Combine(_root, "ddl");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterCreateTableInTransaction_LaterWritesSurviveReopen(bool singleFile)
    {
        var path = PathFor(singleFile);

        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE TABLE u (id INTEGER PRIMARY KEY)");
            Exec(connection, "ROLLBACK");

            // Ordinary writes after the transaction: they report success and must be there after the reopen.
            Exec(connection, "UPDATE t SET n = 7 WHERE id = 1");
            Exec(connection, "INSERT INTO t (id, n) VALUES (2, 20)");
            Assert.Equal(27L, Scalar(connection, "SELECT SUM(n) FROM t"));

            // And the connection is out of the transaction: a new BEGIN is accepted.
            Exec(connection, "BEGIN");
            Exec(connection, "ROLLBACK");
        }

        using var reopened = Open(path);
        Assert.Equal(27L, Scalar(reopened, "SELECT SUM(n) FROM t"));

        // Issue #974 (D1): the rolled-back CREATE TABLE is undone, as in SQLite — u no longer exists. #969 pinned the
        // old behaviour (the table stayed as an empty table) before the owner decided D1: DDL joins the transaction.
        Assert.Equal(
            0L,
            Scalar(reopened, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'u'"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterCreateTableInTransaction_LaterWritesSurviveReopen(bool singleFile)
    {
        var path = PathFor(singleFile);

        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE TABLE u (id INTEGER PRIMARY KEY)");
            Exec(connection, "COMMIT");

            Exec(connection, "UPDATE t SET n = 7 WHERE id = 1");
            Exec(connection, "INSERT INTO t (id, n) VALUES (2, 20)");
            Assert.Equal(27L, Scalar(connection, "SELECT SUM(n) FROM t"));
        }

        using var reopened = Open(path);
        Assert.Equal(27L, Scalar(reopened, "SELECT SUM(n) FROM t"));
        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM u"));
    }
}
