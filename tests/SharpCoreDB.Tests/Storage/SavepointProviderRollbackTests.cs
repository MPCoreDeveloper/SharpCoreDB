// <copyright file="SavepointProviderRollbackTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #995: on the directory layout a <c>ROLLBACK TO SAVEPOINT</c> did not remove the rows inserted after the
/// savepoint when the statements ran through the ADO.NET provider — the provider flushed the write-behind transaction
/// buffers after every write statement, so the row had left the buffers the directory savepoint snapshots.
/// </summary>
public sealed class SavepointProviderRollbackTests : IDisposable
{
    private const string Password = "savepoint-provider-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_sp_provider_{Guid.NewGuid():N}");

    public SavepointProviderRollbackTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "sp.scdb") : Path.Combine(_root, "sp");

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
    public void RollbackToSavepoint_ThroughTheProvider_RemovesRowsInsertedAfterIt(bool singleFile)
    {
        string path = PathFor(singleFile);

        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "BEGIN");
            Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
            Exec(connection, "SAVEPOINT s");
            Exec(connection, "INSERT INTO t (id, n) VALUES (2, 20)");
            Exec(connection, "ROLLBACK TO SAVEPOINT s");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(10L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollbackToSavepoint_ThroughTheProvider_RestoresAnUpdateMadeAfterIt(bool singleFile)
    {
        string path = PathFor(singleFile);

        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
            Exec(connection, "BEGIN");
            Exec(connection, "SAVEPOINT s");
            Exec(connection, "UPDATE t SET n = 99 WHERE id = 1");
            Exec(connection, "ROLLBACK TO SAVEPOINT s");
            Exec(connection, "COMMIT");
        }

        using var reopened = Open(path);
        Assert.Equal(10L, Scalar(reopened, "SELECT n FROM t WHERE id = 1"));
    }
}
