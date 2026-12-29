// <copyright file="UniqueKeyRulesParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Epic #989, step 2 (issue #1105): the shared unique-key rules keep CREATE UNIQUE INDEX, ALTER TABLE ADD UNIQUE,
/// INSERT and UPDATE in agreement on both layouts, including the NOCASE and RTRIM collations that used to canonicalise
/// differently in the two copies.
/// </summary>
public sealed class UniqueKeyRulesParityTests : IDisposable
{
    private const string Password = "unique-key-rules-password";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_unique_rules_{Guid.NewGuid():N}");

    public UniqueKeyRulesParityTests() => Directory.CreateDirectory(_root);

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
            // best-effort cleanup
        }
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

    private static InvalidOperationException AssertRefused(SharpCoreDBConnection connection, string sql)
    {
        var error = Assert.ThrowsAny<Exception>(() => Exec(connection, sql));
        return Assert.IsType<InvalidOperationException>(error.GetBaseException());
    }

    private string NewPath(bool singleFile, string name)
    {
        string dir = Path.Combine(_root, $"{name}_{(singleFile ? "sf" : "dir")}");
        Directory.CreateDirectory(dir);
        return singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateUniqueIndex_AndWrites_EnforceTheSameCollatedKey(bool singleFile)
    {
        using var connection = Open(NewPath(singleFile, "create_index"));
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE, b TEXT COLLATE RTRIM)");
        Exec(connection, "INSERT INTO t VALUES (1,'b','x')");
        Exec(connection, "INSERT INTO t VALUES (2,'B','x ')");

        AssertRefused(connection, "CREATE UNIQUE INDEX ux_a ON t(a)");
        AssertRefused(connection, "CREATE UNIQUE INDEX ux_b ON t(b)");

        Exec(connection, "DELETE FROM t WHERE id = 2");
        Exec(connection, "CREATE UNIQUE INDEX ux_a ON t(a)");
        AssertRefused(connection, "INSERT INTO t VALUES (3,'B','y')");
        Exec(connection, "INSERT INTO t VALUES (3,'c','y')");
        AssertRefused(connection, "UPDATE t SET a = 'B' WHERE id = 3");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableAddUnique_AndWrites_EnforceTheSameCollatedKey(bool singleFile)
    {
        using var connection = Open(NewPath(singleFile, "alter_unique"));
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE, b TEXT COLLATE RTRIM)");
        Exec(connection, "INSERT INTO t VALUES (1,'b','x')");
        Exec(connection, "INSERT INTO t VALUES (2,'B','x ')");

        AssertRefused(connection, "ALTER TABLE t ADD CONSTRAINT uq_a UNIQUE (a)");
        AssertRefused(connection, "ALTER TABLE t ADD CONSTRAINT uq_b UNIQUE (b)");

        Exec(connection, "DELETE FROM t WHERE id = 2");
        Exec(connection, "ALTER TABLE t ADD CONSTRAINT uq_a UNIQUE (a)");
        AssertRefused(connection, "INSERT INTO t VALUES (3,'B','y')");
        Exec(connection, "INSERT INTO t VALUES (3,'c','y')");
        AssertRefused(connection, "UPDATE t SET a = 'B' WHERE id = 3");
    }
}
