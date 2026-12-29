// <copyright file="DirectoryDdlKillTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Diagnostics;
using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1097 section 3: DDL inside a directory-layout transaction when the process is killed before <c>COMMIT</c>.
/// The directory layout rewrites or moves the data file immediately and saves metadata eagerly, so without a durable
/// DDL undo image the next open found the rewritten file (with the transaction's uncommitted rows) and the new
/// schema. Each test starts a child process that runs the transaction and kills itself before COMMIT; the parent
/// reopens and expects the pre-transaction rows and schema back.
/// </summary>
public sealed class DirectoryDdlKillTests : IDisposable
{
    private const string Password = "directory-ddl-kill-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_ddl_kill_{Guid.NewGuid():N}");

    public DirectoryDdlKillTests() => Directory.CreateDirectory(_root);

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

    private string NewPath(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "db");
    }

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static void Seed(string path)
    {
        using var connection = Open(path);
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

    private void RunProbeAndKill(string path, string sql, string name)
    {
        var sentinel = Path.Combine(_root, $"probe-reached-kill-{name}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~DirectoryDdlKillProbe");
        startInfo.Environment["SCDB_DDL_KILL_PATH"] = path;
        startInfo.Environment["SCDB_DDL_KILL_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_DDL_KILL_SQL"] = sql;

        using var child = Process.Start(startInfo)!;
        var stdout = child.StandardOutput.ReadToEnd();
        var stderr = child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(120_000), "the probe process did not end");
        Assert.True(
            File.Exists(sentinel),
            $"the probe did not reach the kill point (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");
    }

    private const string OriginalRows = "1,x,10 2,y,20 3,z,30";

    [Fact]
    public void KilledAfterInsertAndAddColumn_RestoresCommittedRowsAndSchema()
    {
        string path = NewPath("insert_add_column");
        Seed(path);
        RunProbeAndKill(path, "INSERT INTO t VALUES (4,'q',40); ALTER TABLE t ADD COLUMN c INTEGER", "insert_add_column");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterUpdateAndAddColumn_DiscardsTheUpdate()
    {
        string path = NewPath("update_add_column");
        Seed(path);
        RunProbeAndKill(path, "UPDATE t SET n = 0 WHERE id = 1; ALTER TABLE t ADD COLUMN c INTEGER", "update_add_column");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterDeleteAndAddColumn_KeepsTheDeletedRow()
    {
        string path = NewPath("delete_add_column");
        Seed(path);
        RunProbeAndKill(path, "DELETE FROM t WHERE id = 2; ALTER TABLE t ADD COLUMN c INTEGER", "delete_add_column");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterDropColumn_RestoresTheColumnAndValues()
    {
        string path = NewPath("drop_column");
        Seed(path);
        RunProbeAndKill(path, "UPDATE t SET a = 'k' WHERE id = 1; ALTER TABLE t DROP COLUMN n", "drop_column");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterRenameTo_KeepsTheOldTableName()
    {
        string path = NewPath("rename_to");
        Seed(path);
        RunProbeAndKill(path, "UPDATE t SET n = 0 WHERE id = 1; ALTER TABLE t RENAME TO v", "rename_to");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
        Assert.Equal("ERR:no such table: v", ReadTable(reopened, "v"));
    }

    [Fact]
    public void KilledAfterDropTable_KeepsTheTableAndRows()
    {
        string path = NewPath("drop_table");
        Seed(path);
        RunProbeAndKill(path, "DROP TABLE t", "drop_table");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterCreateTable_RemovesTheNewTable()
    {
        string path = NewPath("create_table");
        Seed(path);
        RunProbeAndKill(path, "CREATE TABLE u (id INTEGER PRIMARY KEY, x TEXT); INSERT INTO u VALUES (1,'n')", "create_table");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
        Assert.Equal("ERR:no such table: u", ReadTable(reopened, "u"));
    }

    [Fact]
    public void KilledAfterDropThenCreateSameName_KeepsTheOriginalTable()
    {
        string path = NewPath("drop_create");
        Seed(path);
        RunProbeAndKill(
            path,
            "DROP TABLE t; CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER); INSERT INTO t VALUES (7,'q',70)",
            "drop_create");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void KilledAfterInsertIntoOtherTableAndAddColumn_StillUndoesTheOtherTableInsert()
    {
        string path = NewPath("other_table_insert");
        Seed(path);
        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE other (id INTEGER PRIMARY KEY, v TEXT)");
            Exec(connection, "INSERT INTO other VALUES (1,'old')");
        }

        RunProbeAndKill(
            path,
            "INSERT INTO other VALUES (2,'new'); ALTER TABLE t ADD COLUMN c INTEGER",
            "other_table_insert");

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
        using var command = reopened.CreateCommand();
        command.CommandText = "SELECT * FROM other ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add($"{reader.GetValue(0)}:{reader.GetValue(1)}");
        }

        Assert.Equal("1:old", string.Join(" ", rows));
    }

    [Fact]
    public void ClosedConnectionWithOpenAddColumnTransaction_ReopenRestoresOriginalRows()
    {
        string path = NewPath("closed_add_column");
        Seed(path);
        using (var connection = Open(path))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "INSERT INTO t VALUES (4,'q',40)");
            Exec(connection, "ALTER TABLE t ADD COLUMN c INTEGER");
        }

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void ClosedConnectionWithOpenDropCreateTransaction_ReopenRestoresOriginalRows()
    {
        string path = NewPath("closed_drop_create");
        Seed(path);
        using (var connection = Open(path))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "DROP TABLE t");
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
            Exec(connection, "INSERT INTO t VALUES (7,'q',70)");
        }

        using var reopened = Open(path);
        Assert.Equal(OriginalRows, ReadTable(reopened, "t"));
    }

    [Fact]
    public void CommittedTransactionWithDdl_KeepsTheSchemaChangeAndRemovesTheUndoImage()
    {
        string path = NewPath("committed_ddl");
        Seed(path);
        using (var connection = Open(path))
        {
            foreach (var statement in new[]
            {
                "BEGIN",
                "UPDATE t SET n = 0 WHERE id = 1",
                "ALTER TABLE t ADD COLUMN c INTEGER",
                "INSERT INTO t VALUES (4,'q',40,400)",
                "COMMIT",
            })
            {
                Exec(connection, statement);
            }
        }

        Assert.False(File.Exists(Path.Combine(path, "ddl.undo")));
        using var reopened = Open(path);
        Assert.Equal("1,x,0, 2,y,20, 3,z,30, 4,q,40,400", ReadTable(reopened, "t"));
    }
}

/// <summary>
/// The child half of <see cref="DirectoryDdlKillTests"/> (issue #1097 section 3): runs the scenario's transaction
/// against the directory database and kills its own process before COMMIT. Without the probe environment variables it
/// is a no-op, so an ordinary run of the suite is unaffected.
/// </summary>
public sealed class DirectoryDdlKillProbe
{
    [Fact]
    public void RunTheTransaction_ThenKillTheProcess()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_DDL_KILL_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_DDL_KILL_SENTINEL");
        var sql = Environment.GetEnvironmentVariable("SCDB_DDL_KILL_SQL");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel) || string.IsNullOrEmpty(sql))
        {
            return;   // not the child process: nothing to do
        }

        Assert.False(string.IsNullOrEmpty(path));
        var connection = new SharpCoreDBConnection($"Path={path};Password=directory-ddl-kill-password");
        connection.Open();
        using (var begin = connection.CreateCommand())
        {
            begin.CommandText = "BEGIN";
            begin.ExecuteNonQuery();
        }

        foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        // Everything the scenario wrote is on disk now; the kill comes before COMMIT — the reporter's scenario.
        File.WriteAllText(sentinel, "reached");
        Process.GetCurrentProcess().Kill();

        using var halt = new ManualResetEventSlim(false);
        halt.Wait();
    }
}
