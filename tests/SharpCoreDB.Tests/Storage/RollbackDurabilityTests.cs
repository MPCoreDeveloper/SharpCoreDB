// <copyright file="RollbackDurabilityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #970 (outside review of 26 December 2026, appendix E.11 — spec 017): on the single-file layout a
/// <c>ROLLBACK</c> could leave a file the next open cannot read ("Checksum mismatch for block 'table:t:data'").
/// Two sequences, measured 10 of 10 times on the published 2.3.21:
/// <list type="bullet">
/// <item>a process kill right after the rollback returned;</item>
/// <item>a connection closed inside the transaction that follows the rollback (no crash at all).</item>
/// </list>
/// The open connection shows the right values in both cases — the value has to be read after reopening.
/// </summary>
public sealed class RollbackDurabilityTests : IDisposable
{
    private const string Password = "rollback-durability-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_rollback_durability_{Guid.NewGuid():N}");

    public RollbackDurabilityTests() => Directory.CreateDirectory(_root);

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

    private string DatabasePath => Path.Combine(_root, "rb.scdb");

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

    private static void SeedFiftyRows(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        for (var i = 1; i <= 50; i++)
        {
            Exec(connection, $"INSERT INTO t (id, n) VALUES ({i}, {i})");
        }
    }

    [Fact]
    public void Rollback_ThenProcessKilled_ReopenReadsTheRestoredRows()
    {
        using (var connection = Open(DatabasePath))
        {
            SeedFiftyRows(connection);
        }

        string killed = Path.Combine(_root, "killed.scdb");
        using (var connection = Open(DatabasePath))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
            Exec(connection, "ROLLBACK");

            // A process kill right after the rollback leaves exactly the files on disk at this moment: take them
            // before this handle closes (a clean close is not what the review killed — the unreopenable file was).
            File.Copy(DatabasePath, killed, overwrite: true);
            if (File.Exists(DatabasePath + ".txn.bak"))
            {
                File.Copy(DatabasePath + ".txn.bak", killed + ".txn.bak", overwrite: true);
            }
        }

        using var reopened = Open(killed);
        Assert.Equal(1275L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }

    [Fact]
    public void Rollback_ThenTheNextTransactionClosedInside_ReopenReadsTheRestoredRows()
    {
        using (var connection = Open(DatabasePath))
        {
            SeedFiftyRows(connection);
        }

        using (var connection = Open(DatabasePath))
        {
            using (var tx = connection.BeginTransaction())
            {
                Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");   // disposed without Commit: rolled back
            }

            _ = connection.BeginTransaction();
            Exec(connection, "UPDATE t SET n = 0 WHERE id = 1");
        }   // the connection closes inside the second transaction — no crash needed

        using var reopened = Open(DatabasePath);
        Assert.Equal(1275L, Scalar(reopened, "SELECT SUM(n) FROM t"));
    }
}
