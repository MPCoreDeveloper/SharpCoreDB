// <copyright file="DdlIndexViewInTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #974 follow-up (decision D1): the DDL transaction log covered CREATE TABLE, DROP TABLE and ALTER TABLE …
/// ADD COLUMN, but <c>CREATE</c>/<c>DROP INDEX</c> and <c>CREATE</c>/<c>DROP VIEW</c> inside <c>BEGIN</c> stayed
/// behind after <c>ROLLBACK</c> — SQLite undoes them like every other schema change. Each case runs on both storage
/// layouts and is checked again after a reopen.
/// </summary>
public sealed class DdlIndexViewInTransactionTests : IDisposable
{
    private const string Password = "ddl-index-view-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ddl_idx_{Guid.NewGuid():N}");

    public DdlIndexViewInTransactionTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "di.scdb") : Path.Combine(_root, "di");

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

    private static long IndexCount(SharpCoreDBConnection connection, string name) =>
        Scalar(connection, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{name}'");

    private static long ViewCount(SharpCoreDBConnection connection, string name) =>
        Scalar(connection, $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'view' AND name = '{name}'");

    /// <summary>Base table for the cases: rows (1, 10), (2, 20).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1, 10)");
        Exec(connection, "INSERT INTO t VALUES (2, 20)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterCreateIndex_DropsTheIndex_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE INDEX ix_t_n ON t (n)");
            Assert.Equal(1L, IndexCount(connection, "ix_t_n"));
            Exec(connection, "ROLLBACK");

            Assert.Equal(0L, IndexCount(connection, "ix_t_n"));
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(0L, IndexCount(reopened, "ix_t_n"));
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterCreateIndex_KeepsTheIndex_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE INDEX ix_t_n ON t (n)");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(1L, IndexCount(reopened, "ix_t_n"));
        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM t WHERE n = 20"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterDropIndex_RestoresTheIndex_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "CREATE INDEX ix_t_n ON t (n)");
            Assert.Equal(1L, IndexCount(connection, "ix_t_n"));

            Exec(connection, "BEGIN");
            Exec(connection, "DROP INDEX ix_t_n");
            Assert.Equal(0L, IndexCount(connection, "ix_t_n"));
            Exec(connection, "ROLLBACK");

            Assert.Equal(1L, IndexCount(connection, "ix_t_n"));
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM t WHERE n = 20"));
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(1L, IndexCount(reopened, "ix_t_n"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterCreateView_DropsTheView_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE VIEW v AS SELECT id, n FROM t");
            Assert.Equal(1L, ViewCount(connection, "v"));
            Assert.Equal(2L, Scalar(connection, "SELECT COUNT(*) FROM v"));
            Exec(connection, "ROLLBACK");

            Assert.Equal(0L, ViewCount(connection, "v"));
            Assert.ThrowsAny<Exception>(() => Scalar(connection, "SELECT COUNT(*) FROM v"));
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(0L, ViewCount(reopened, "v"));
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterDropView_RestoresTheView_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "CREATE VIEW v AS SELECT id, n FROM t");
            Assert.Equal(1L, ViewCount(connection, "v"));

            Exec(connection, "BEGIN");
            Exec(connection, "DROP VIEW v");
            Assert.Equal(0L, ViewCount(connection, "v"));
            Exec(connection, "ROLLBACK");

            Assert.Equal(1L, ViewCount(connection, "v"));
            Assert.Equal(30L, Scalar(connection, "SELECT SUM(n) FROM v"));
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(1L, ViewCount(reopened, "v"));
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM v"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterCreateView_KeepsTheView_BothLayouts(bool singleFile)
    {
        using (var connection = Open(PathFor(singleFile)))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "CREATE VIEW v AS SELECT id, n FROM t");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal(1L, ViewCount(reopened, "v"));
        Assert.Equal(30L, Scalar(reopened, "SELECT SUM(n) FROM v"));
    }
}
