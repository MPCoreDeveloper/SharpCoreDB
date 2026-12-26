// <copyright file="DdlInTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #974 (outside review E.3, owner decision D1): DDL joins the transaction, as in SQLite — a
/// <c>CREATE TABLE</c>, <c>DROP TABLE</c> or <c>ALTER TABLE … ADD COLUMN</c> inside <c>BEGIN</c> is undone by
/// <c>ROLLBACK</c> and kept by <c>COMMIT</c>, the same way on both storage layouts.
/// </summary>
public sealed class DdlInTransactionTests : IDisposable
{
    private const string Password = "ddl-transaction-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ddl_tx_{Guid.NewGuid():N}");

    public DdlInTransactionTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "dt.scdb") : Path.Combine(_root, "dt");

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
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static long TableCount(SharpCoreDBConnection connection, string name) =>
        Scalar(connection, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{name}'");

    private static bool HasColumn(SharpCoreDBConnection connection, string column)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {column} FROM t";
            command.ExecuteScalar();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Base table of the acceptance table: rows (1,'x',10), (2,'y',20).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterDropTable_RestoresTable_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "DROP TABLE t");
        Assert.Equal(0L, TableCount(connection, "t"));   // gone for the rest of the transaction, as in SQLite
        Exec(connection, "ROLLBACK");

        Assert.Equal(1L, TableCount(connection, "t"));
        Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterCreateTable_RemovesTable_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "CREATE TABLE u (x INTEGER)");
        Assert.Equal(1L, TableCount(connection, "u"));
        Exec(connection, "ROLLBACK");

        Assert.Equal(0L, TableCount(connection, "u"));
        Assert.Equal(1L, TableCount(connection, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterCreateTable_KeepsTableAfterReopen_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE TABLE u (x INTEGER)");
            Exec(connection, "INSERT INTO u VALUES (7)");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(1L, TableCount(reopened, "u"));
        Assert.Equal(7L, Scalar(reopened, "SELECT SUM(x) FROM u"));
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterAlterTable_RestoresSchema_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "ALTER TABLE t ADD COLUMN c INTEGER");
        Assert.True(HasColumn(connection, "c"));
        Exec(connection, "ROLLBACK");

        Assert.False(HasColumn(connection, "c"));
        Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterDropTable_RemovesTableAfterReopen_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "DROP TABLE t");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(0L, TableCount(reopened, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollbackToSavepoint_UndoesDdlAfterTheSavepoint_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "SAVEPOINT s");
        Exec(connection, "CREATE TABLE w (x INTEGER)");
        Exec(connection, "DROP TABLE t");
        Assert.Equal(0L, TableCount(connection, "t"));

        Exec(connection, "ROLLBACK TO SAVEPOINT s");
        Assert.Equal(0L, TableCount(connection, "w"));
        Assert.Equal(1L, TableCount(connection, "t"));
        Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));

        Exec(connection, "ROLLBACK");
        Assert.Equal(1L, TableCount(connection, "t"));
        Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterCreateAlterDropInOneTransaction_RestoresOriginalState_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "CREATE TABLE u (x INTEGER)");
        Exec(connection, "INSERT INTO u VALUES (5)");
        Exec(connection, "DROP TABLE t");
        Exec(connection, "ALTER TABLE u ADD COLUMN c TEXT");
        Exec(connection, "ROLLBACK");

        Assert.Equal(1L, TableCount(connection, "t"));
        Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
        Assert.Equal(0L, TableCount(connection, "u"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterAlterTableWithUncommittedUpdate_KeepsTheCommittedRows_BothLayouts(bool singleFile)
    {
        // The regression the reporter measured on #975: UPDATE, ALTER TABLE ADD COLUMN, ROLLBACK gave (1, 0).
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
            Exec(connection, "ALTER TABLE t ADD COLUMN c INTEGER");
            Exec(connection, "ROLLBACK");

            Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
            Assert.Equal(2L, Scalar(connection, "SELECT COUNT(*) FROM t"));
        }

        using var reopened = Open(path);
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM t"));
        Assert.Equal(2L, Scalar(reopened, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterAlterTableWithUncommittedDelete_KeepsTheRow_BothLayouts(bool singleFile)
    {
        // The second row of the reporter's table: DELETE, ALTER TABLE ADD COLUMN, ROLLBACK left only (2, 20).
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "DELETE FROM t WHERE id = 1");
            Exec(connection, "ALTER TABLE t ADD COLUMN c INTEGER");
            Exec(connection, "ROLLBACK");

            Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM t"));
            Assert.Equal(2L, Scalar(connection, "SELECT COUNT(*) FROM t"));
        }

        using var reopened = Open(path);
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SecondTransaction_AfterRollbackOfDdl_SeesRestoredState_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "CREATE TABLE u (x INTEGER)");
        Exec(connection, "ROLLBACK");
        Assert.Equal(0L, TableCount(connection, "u"));

        // The connection is out of the transaction and the catalogue is the restored one.
        Exec(connection, "BEGIN");
        Exec(connection, "CREATE TABLE u (y TEXT)");
        Exec(connection, "COMMIT");
        Assert.Equal(1L, TableCount(connection, "u"));
        Exec(connection, "INSERT INTO u VALUES ('after')");
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM u"));
    }
}
