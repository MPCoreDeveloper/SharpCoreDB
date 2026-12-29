// <copyright file="DdlTransactionEdgeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1097: DDL inside a transaction — DROP + CREATE of the same table, UPDATE before DROP COLUMN / RENAME TO,
/// DROP COLUMN and RENAME TO rolled back, and a connection closed with a transaction still open. Every result below
/// is what SQLite answers, read after closing and reopening the database.
/// </summary>
public sealed class DdlTransactionEdgeTests : IDisposable
{
    private const string Password = "ddl-transaction-edge-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ddl_tx_edge_{Guid.NewGuid():N}");

    public DdlTransactionEdgeTests() => Directory.CreateDirectory(_root);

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

    private string NewPath(bool singleFile, string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
    }

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void ExecBatch(SharpCoreDBConnection connection, string statements)
    {
        foreach (var statement in statements.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Exec(connection, statement);
        }
    }

    private static string ReadTable(SharpCoreDBConnection connection, string table)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY id";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount)
                    .Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
            }

            return string.Join(" ", rows);
        }
        catch (Exception ex)
        {
            return "ERR:" + ex.GetBaseException().Message;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DropThenCreateSameTable_Commit_KeepsOnlyTheNewRow(bool singleFile)
    {
        string path = NewPath(singleFile, "drop_create_commit");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; DROP TABLE t; CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER); " +
                "INSERT INTO t VALUES (7,'q',70); COMMIT");
            Assert.Equal("7,q,70", ReadTable(connection, "t"));
        }

        using var reopened = Open(path);
        Assert.Equal("7,q,70", ReadTable(reopened, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DropThenCreateSameTable_Rollback_KeepsTheOriginalTableAndRows(bool singleFile)
    {
        string path = NewPath(singleFile, "drop_create_rollback");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; DROP TABLE t; CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER); " +
                "INSERT INTO t VALUES (7,'q',70); ROLLBACK");
            Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(connection, "t"));
        }

        using var reopened = Open(path);
        Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(reopened, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateThenDropColumn_Commit_KeepsAllRowsWithoutTheDroppedColumn(bool singleFile)
    {
        string path = NewPath(singleFile, "update_drop_column_commit");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; UPDATE t SET a = 'k' WHERE id = 1; ALTER TABLE t DROP COLUMN n; COMMIT");
            Assert.Equal("1,k 2,y 3,z", ReadTable(connection, "t"));
        }

        using var reopened = Open(path);
        Assert.Equal("1,k 2,y 3,z", ReadTable(reopened, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DropColumnThenRollback_RestoresTheColumnAndItsValues(bool singleFile)
    {
        string path = NewPath(singleFile, "drop_column_rollback");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; ALTER TABLE t DROP COLUMN n; ROLLBACK");
            Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(connection, "t"));
        }

        using var reopened = Open(path);
        Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(reopened, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateThenRenameTo_Commit_KeepsTheUpdateUnderTheNewName(bool singleFile)
    {
        string path = NewPath(singleFile, "update_rename_commit");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; UPDATE t SET n = 0 WHERE id = 1; ALTER TABLE t RENAME TO v; COMMIT");
            Assert.Equal("ERR:no such table: t", ReadTable(connection, "t"));
            Assert.Equal("1,x,0 2,y,20 3,z,30", ReadTable(connection, "v"));
        }

        using var reopened = Open(path);
        Assert.Equal("1,x,0 2,y,20 3,z,30", ReadTable(reopened, "v"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenameToThenRollback_KeepsTheOldTableName(bool singleFile)
    {
        string path = NewPath(singleFile, "rename_rollback");
        using (var connection = Open(path))
        {
            Seed(connection);
            ExecBatch(connection, "BEGIN; ALTER TABLE t RENAME TO v; ROLLBACK");
            Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(connection, "t"));
            Assert.Equal("ERR:no such table: v", ReadTable(connection, "v"));
        }

        using var reopened = Open(path);
        Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(reopened, "t"));
        Assert.Equal("ERR:no such table: v", ReadTable(reopened, "v"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConnectionClosedWithOpenTransaction_RollsBackAndAllowsTheNextBegin(bool singleFile)
    {
        string path = NewPath(singleFile, "closed_connection");
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
        }

        using (var reopened = Open(path))
        {
            Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(reopened, "t"));
            ExecBatch(reopened, "BEGIN; UPDATE t SET n = 5 WHERE id = 1; COMMIT");
            Assert.Equal("1,x,5 2,y,20 3,z,30", ReadTable(reopened, "t"));
        }

        using var reopenedAgain = Open(path);
        Assert.Equal("1,x,5 2,y,20 3,z,30", ReadTable(reopenedAgain, "t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConnectionClosedAfterUpdateAndAddColumn_LeavesNothingChanged(bool singleFile)
    {
        string path = NewPath(singleFile, "closed_connection_alter");
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
            Exec(connection, "ALTER TABLE t ADD COLUMN c INTEGER");
        }

        using var reopened = Open(path);
        Assert.Equal("1,x,10 2,y,20 3,z,30", ReadTable(reopened, "t"));
    }
}
