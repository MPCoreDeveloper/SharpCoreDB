// <copyright file="CloseTransactionRecoveryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1160: closing a connection with an open transaction must roll the transaction back and discard its
/// recovery artifacts, so later commits on the shared instance survive a reopen. A second issue: on the directory
/// layout, ALTER TABLE inside a transaction after an UPDATE or DELETE failed with the data file locked.
/// </summary>
public sealed class CloseTransactionRecoveryTests : IDisposable
{
    private const string Password = "close-transaction-recovery-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_close_tx_{Guid.NewGuid():N}");

    public CloseTransactionRecoveryTests() => Directory.CreateDirectory(_root);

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

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string ReadTable(SharpCoreDBConnection connection, string table = "t")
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

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
    }

    [Theory]
    [InlineData(true, "INSERT INTO t VALUES (8,'u',80)")]
    [InlineData(false, "INSERT INTO t VALUES (8,'u',80)")]
    [InlineData(true, "UPDATE t SET n = 99 WHERE id = 1")]
    [InlineData(false, "UPDATE t SET n = 99 WHERE id = 1")]
    [InlineData(true, "ALTER TABLE t ADD COLUMN c INTEGER")]
    [InlineData(false, "ALTER TABLE t ADD COLUMN c INTEGER")]
    [InlineData(true, "DROP TABLE t; CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER); INSERT INTO t VALUES (9,'r',90)")]
    [InlineData(false, "DROP TABLE t; CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER); INSERT INTO t VALUES (9,'r',90)")]
    public void ClosingConnectionWithOpenTransaction_LaterCommitSurvivesReopen(bool singleFile, string abandonedSql)
    {
        string path = NewPath(singleFile, "later_" + Math.Abs(abandonedSql.GetHashCode(StringComparison.Ordinal)));
        using (var other = Open(path))
        {
            Seed(other);

            using (var closing = Open(path))
            {
                Exec(closing, "BEGIN");
                foreach (var statement in abandonedSql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Exec(closing, statement);
                }
            }

            Exec(other, "INSERT INTO t VALUES (4,'w',40)");
            Assert.Contains("4,w,40", ReadTable(other));
        }

        using var reopened = Open(path);
        var rows = ReadTable(reopened);
        Assert.Contains("4,w,40", rows);
        Assert.Contains("1,x,10", rows);
        Assert.Contains("2,y,20", rows);
        Assert.Contains("3,z,30", rows);
        if (!abandonedSql.Contains("ALTER", StringComparison.Ordinal))
        {
            Assert.DoesNotContain("8,u,80", rows);
            Assert.DoesNotContain("9,r,90", rows);
            Assert.DoesNotContain("1,x,99", rows);
        }
    }

    [Theory]
    [InlineData("UPDATE t SET a = 'late' WHERE id = 2")]
    [InlineData("DELETE FROM t WHERE id = 2")]
    public void Directory_AlterTableInTransactionAfterUpdateOrDelete_DoesNotFailWithFileLock(string precedingSql)
    {
        string path = NewPath(singleFile: false, "alter_" + Math.Abs(precedingSql.GetHashCode(StringComparison.Ordinal)));
        using (var connection = Open(path))
        {
            Seed(connection);
            Exec(connection, precedingSql);
            Exec(connection, "BEGIN");
            Exec(connection, "ALTER TABLE t ADD COLUMN d INTEGER");
            Exec(connection, "COMMIT");
            Assert.StartsWith("1,x,10,", ReadTable(connection));
        }

        using var reopened = Open(path);
        var rows = ReadTable(reopened);
        if (precedingSql.StartsWith("DELETE", StringComparison.Ordinal))
        {
            Assert.DoesNotContain("2,", rows);
            Assert.Contains("3,z,30,", rows);
        }
        else
        {
            Assert.Contains("2,", rows);
        }
    }
}
