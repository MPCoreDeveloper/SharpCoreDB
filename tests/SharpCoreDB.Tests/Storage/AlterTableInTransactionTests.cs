// <copyright file="AlterTableInTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1004: on the directory layout <c>ALTER TABLE … ADD COLUMN</c> after a write in the same transaction lost
/// committed rows — the transaction committed without an error, but the rows it did not touch were gone. The ADD
/// COLUMN rewrite swaps in a new data file (which already carries the transaction's rows), and the storage buffers of
/// the old layout were then re-applied at the wrong offsets at COMMIT.
/// </summary>
public sealed class AlterTableInTransactionTests : IDisposable
{
    private const string Password = "alter-in-transaction-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_alter_tx_{Guid.NewGuid():N}");

    public AlterTableInTransactionTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "at.scdb") : Path.Combine(_root, "at");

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

    private static string Rows(SharpCoreDBConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, n FROM t ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add($"{Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)}:{Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        return string.Join(",", rows);
    }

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

    /// <summary>Base table of the issue: (1, 10), (2, 20), (3, 30).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        for (int id = 1; id <= 3; id++)
        {
            Exec(connection, $"INSERT INTO t (id, n) VALUES ({id}, {id * 10})");
        }
    }

    private void RunTransaction(bool singleFile, params string[] statements)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            foreach (var statement in statements)
            {
                Exec(connection, statement);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterAlterTableAlone_KeepsAllRows_BothLayouts(bool singleFile)
    {
        RunTransaction(singleFile, "ALTER TABLE t ADD COLUMN c INTEGER", "COMMIT");

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal("1:10,2:20,3:30", Rows(reopened));
        Assert.True(HasColumn(reopened, "c"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterInsertAndAlter_KeepsAllRows_BothLayouts(bool singleFile)
    {
        RunTransaction(singleFile, "INSERT INTO t (id, n) VALUES (4, 40)", "ALTER TABLE t ADD COLUMN c INTEGER", "COMMIT");

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal("1:10,2:20,3:30,4:40", Rows(reopened));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterUpdateAndAlter_KeepsAllRows_BothLayouts(bool singleFile)
    {
        RunTransaction(singleFile, "UPDATE t SET n = 0 WHERE id = 1", "ALTER TABLE t ADD COLUMN c INTEGER", "COMMIT");

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal("1:0,2:20,3:30", Rows(reopened));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Commit_AfterDeleteAndAlter_KeepsTheRest_BothLayouts(bool singleFile)
    {
        RunTransaction(singleFile, "DELETE FROM t WHERE id = 1", "ALTER TABLE t ADD COLUMN c INTEGER", "COMMIT");

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal("2:20,3:30", Rows(reopened));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rollback_AfterInsertAndAlter_RestoresOriginalRows_BothLayouts(bool singleFile)
    {
        RunTransaction(singleFile, "INSERT INTO t (id, n) VALUES (4, 40)", "ALTER TABLE t ADD COLUMN c INTEGER", "ROLLBACK");

        using var reopened = Open(PathFor(singleFile));
        Assert.Equal("1:10,2:20,3:30", Rows(reopened));
        Assert.False(HasColumn(reopened, "c"));
    }
}
