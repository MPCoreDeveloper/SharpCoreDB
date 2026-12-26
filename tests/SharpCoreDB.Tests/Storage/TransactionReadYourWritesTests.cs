// <copyright file="TransactionReadYourWritesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #975 (outside review E.12): on the directory layout a transaction read its own UPDATE and DELETE through a
/// point lookup but not through a scan or an aggregate — two answers for one state, on the same connection, inside one
/// transaction. Every read must see the transaction's own writes on both layouts.
/// </summary>
public sealed class TransactionReadYourWritesTests : IDisposable
{
    private const string Password = "read-your-writes-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ryw_{Guid.NewGuid():N}");

    public TransactionReadYourWritesTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "ryw.scdb") : Path.Combine(_root, "ryw");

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

    private static long[] Column(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<long>();
        while (reader.Read())
        {
            values.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return [.. values];
    }

    /// <summary>The base table of the acceptance table: rows (1,'x',10), (2,'y',20), (3,'z',30).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_PointRead_SeesNewValue_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");

        Assert.Equal([0L], Column(connection, "SELECT n FROM t WHERE id = 1"));
        Exec(connection, "ROLLBACK");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_Scan_SeesNewValue_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");

        Assert.Equal([0L, 20L, 30L], Column(connection, "SELECT n FROM t ORDER BY id"));
        Exec(connection, "ROLLBACK");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_Aggregate_SeesNewValue_BothLayouts(bool singleFile)
    {
        // SQLite: 0 + 20 + 30 = 50 (the acceptance table in #975 prints 20, which disagrees with its own row 6:
        // after ROLLBACK the sum is 60, the sum of 10 + 20 + 30).
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");

        Assert.Equal([50L], Column(connection, "SELECT SUM(n) FROM t"));
        Exec(connection, "ROLLBACK");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnDelete_Scan_SeesDeletion_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "DELETE FROM t WHERE id = 1");

        Assert.Equal([2L], Column(connection, "SELECT COUNT(*) FROM t"));
        Assert.Equal([2L, 3L], Column(connection, "SELECT id FROM t ORDER BY id"));
        Assert.Empty(Column(connection, "SELECT n FROM t WHERE id = 1"));
        Exec(connection, "ROLLBACK");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnInsert_Scan_SeesRow_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "INSERT INTO t VALUES (4,'w',40)");

            Assert.Equal([100L], Column(connection, "SELECT SUM(n) FROM t"));
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal([100L], Column(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_AfterRollback_Scan_SeesOriginal_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
        Assert.Equal([50L], Column(connection, "SELECT SUM(n) FROM t"));

        Exec(connection, "ROLLBACK");
        Assert.Equal([60L], Column(connection, "SELECT SUM(n) FROM t"));

        // A second transaction after the ROLLBACK starts from the restored state.
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 1 WHERE id = 2");
        Assert.Equal([41L], Column(connection, "SELECT SUM(n) FROM t"));
        Exec(connection, "ROLLBACK");
        Assert.Equal([60L], Column(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_AfterRollbackToSavepoint_Scan_SeesSavepointState_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
        Exec(connection, "SAVEPOINT s");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 2");
        Assert.Equal([30L], Column(connection, "SELECT SUM(n) FROM t"));

        Exec(connection, "ROLLBACK TO SAVEPOINT s");
        Assert.Equal([50L], Column(connection, "SELECT SUM(n) FROM t"));
        Assert.Equal([0L], Column(connection, "SELECT n FROM t WHERE id = 1"));
        Assert.Equal([20L], Column(connection, "SELECT n FROM t WHERE id = 2"));
        Exec(connection, "ROLLBACK");
        Assert.Equal([60L], Column(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_WhereOnIndexedColumn_SeesNewValue_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "CREATE INDEX ix ON t(n)");

        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");

        Assert.Equal([1L], Column(connection, "SELECT id FROM t WHERE n = 0"));
        Assert.Empty(Column(connection, "SELECT id FROM t WHERE n = 10"));
        Exec(connection, "ROLLBACK");
        Assert.Empty(Column(connection, "SELECT id FROM t WHERE n = 0"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnDelete_CannotBeUpdatedInTheSameTransaction_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");
        Exec(connection, "DELETE FROM t WHERE id = 1");
        Exec(connection, "UPDATE t SET n = 5 WHERE id = 1");

        Assert.Equal([2L], Column(connection, "SELECT COUNT(*) FROM t"));
        Assert.Equal([50L], Column(connection, "SELECT SUM(n) FROM t"));
        Exec(connection, "ROLLBACK");
        Assert.Equal([60L], Column(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Transaction_OwnUpdate_AfterCommit_ReopenSeesNewValue_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
            Exec(connection, "DELETE FROM t WHERE id = 3");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal([20L], Column(reopened, "SELECT SUM(n) FROM t"));
        Assert.Equal([0L, 20L], Column(reopened, "SELECT n FROM t ORDER BY id"));
        Assert.Equal([2L], Column(reopened, "SELECT COUNT(*) FROM t"));
    }
}
