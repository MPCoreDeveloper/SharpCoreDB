// <copyright file="SavepointFollowupTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #995, the three directory-layout cases the reporter found after the first fix: a read inside the transaction
/// flushed the insert to the file (so <c>ROLLBACK TO SAVEPOINT</c> could no longer remove it), the primary key stayed
/// reserved after the rollback, and a covering B-tree index answered with the rolled-back value.
/// </summary>
public sealed class SavepointFollowupTests : IDisposable
{
    private const string Password = "savepoint-followup-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_sp_followup_{Guid.NewGuid():N}");

    public SavepointFollowupTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "sf.scdb") : Path.Combine(_root, "sf");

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

    /// <summary>Base table of the issue: rows (1,'x',10), (2,'y',20), (3,'z',30).</summary>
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
    public void RollbackToSavepoint_AfterReadInTransaction_RemovesInsertedRow_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "SAVEPOINT s");
            Exec(connection, "INSERT INTO t VALUES (9,'new',99)");

            // The read the reporter added: it flushed the buffered row to the file.
            Assert.Equal(99L, Scalar(connection, "SELECT n FROM t WHERE id = 9"));
            Assert.Equal(4L, Scalar(connection, "SELECT COUNT(*) FROM t"));

            Exec(connection, "ROLLBACK TO SAVEPOINT s");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(60L, Scalar(reopened, "SELECT SUM(n) FROM t"));
        Assert.Equal(3L, Scalar(reopened, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollbackToSavepoint_ReleasesTheKeyForReinsert_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "SAVEPOINT s");
            Exec(connection, "INSERT INTO t VALUES (9,'new',99)");
            Exec(connection, "ROLLBACK TO SAVEPOINT s");

            // The key the rolled-back row took is free again.
            Exec(connection, "INSERT INTO t VALUES (9,'again',1)");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(61L, Scalar(reopened, "SELECT SUM(n) FROM t"));
        Assert.Equal(1L, Scalar(reopened, "SELECT n FROM t WHERE id = 9"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollbackToSavepoint_CoveringIndex_ReturnsSavepointValue_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n)");
            Exec(connection, "BEGIN");
            Exec(connection, "SAVEPOINT s");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
            Exec(connection, "ROLLBACK TO SAVEPOINT s");
            Exec(connection, "COMMIT");

            Assert.Equal(10L, Scalar(connection, "SELECT n FROM t WHERE a BETWEEN 'w' AND 'xx'"));
        }

        using var reopened = Open(path);
        Assert.Equal(10L, Scalar(reopened, "SELECT n FROM t WHERE a BETWEEN 'w' AND 'xx'"));
        Assert.Equal(60L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }
}
