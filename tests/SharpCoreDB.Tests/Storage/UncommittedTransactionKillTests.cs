// <copyright file="UncommittedTransactionKillTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Diagnostics;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #928: an uncommitted transaction survived a process kill — on the single-file layout the UPDATE and the
/// INSERT were still there after the reopen; on the directory layout the INSERT was (the UPDATE sat in the storage
/// transaction buffer and vanished, so the transaction came back half applied). Both layouts now undo what a killed
/// process left: the directory layout tombstones the rows its batch undo journal names before <c>Load</c> builds the
/// indexes, and the single-file provider restores the pre-transaction image it writes at <c>BeginTransaction</c>.
/// <para>
/// The last test kills a real child process inside a transaction (the reporter's own scenario) — it starts this test
/// host again with a filter for <see cref="UncommittedTransactionKillProbe"/>, which is a no-op in a normal run.
/// </para>
/// </summary>
public sealed class UncommittedTransactionKillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_kill_tx_{Guid.NewGuid():N}");

    public UncommittedTransactionKillTests() => Directory.CreateDirectory(_root);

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

    private string NewPath(string layout) => Path.Combine(_root, layout == "single-file" ? "bank.scdb" : "bank");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password=kill-tx-password");
        connection.Open();
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO acc (id, n) VALUES (1, 100)");
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void AnAbandonedTransaction_IsUndoneOnTheNextOpen(string layout)
    {
        var path = NewPath(layout);
        using (var connection = Open(path))
        {
            Seed(connection);

            // The transaction is started and never ended: closing the connection rolls it back (issue #1097) and, as
            // of issue #1160, discards its recovery artifacts instead of leaving them for the next open to replay.
            _ = connection.BeginTransaction();
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
        }

        // Issue #1160: closing the connection rolled the transaction back and discarded its recovery artifacts, so
        // nothing stale is replayed over later commits. The process-kill probe test below keeps the crash path pinned.
        var journal = Path.Combine(path, "batch.undo");
        var image = path + ".txn.bak";
        Assert.False(File.Exists(journal), "the closed transaction left its row journal behind");
        Assert.False(File.Exists(image), "the closed transaction left its single-file undo image behind");
        Assert.False(File.Exists(Path.Combine(path, "ddl.undo")), "the closed transaction left its DDL undo image behind");

        using var reopened = Open(path);
        Assert.Equal(1L, Convert.ToInt64(Scalar(reopened, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(reopened, "SELECT n FROM acc WHERE id = 1")));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ACommittedTransaction_RemovesItsJournalAndSurvivesAReopen(string layout)
    {
        var path = NewPath(layout);
        using (var connection = Open(path))
        {
            Seed(connection);
            using (var transaction = connection.BeginTransaction())
            {
                Exec(connection, "UPDATE acc SET n = 7 WHERE id = 1");
                Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
                transaction.Commit();
            }
        }

        Assert.False(File.Exists(Path.Combine(path, "batch.undo")));
        Assert.False(File.Exists(path + ".txn.bak"));

        using var reopened = Open(path);
        Assert.Equal(2L, Convert.ToInt64(Scalar(reopened, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(7L, Convert.ToInt64(Scalar(reopened, "SELECT n FROM acc WHERE id = 1")));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void AProcessKilledInsideATransaction_LeavesNoneOfItAfterReopen(string layout)
    {
        var path = NewPath(layout);
        using (var connection = Open(path))
        {
            Seed(connection);
        }

        var sentinel = Path.Combine(_root, $"probe-reached-kill-{layout}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~UncommittedTransactionKillProbe");
        startInfo.Environment["SCDB_KILL_PROBE_PATH"] = path;
        startInfo.Environment["SCDB_KILL_PROBE_SENTINEL"] = sentinel;

        using var child = Process.Start(startInfo)!;
        var stdout = child.StandardOutput.ReadToEnd();
        var stderr = child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(120_000), "the probe process did not end");
        Assert.True(
            File.Exists(sentinel),
            $"the probe did not reach the kill point (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");

        using var reopened = Open(path);
        Assert.Equal(1L, Convert.ToInt64(Scalar(reopened, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(reopened, "SELECT n FROM acc WHERE id = 1")));
    }
}

/// <summary>
/// The child half of <see cref="UncommittedTransactionKillTests"/> (issue #928): runs a transaction the way the
/// reporter did and kills its own process before the commit. Without the probe environment variables it is a no-op,
/// so an ordinary run of the suite is unaffected.
/// </summary>
public sealed class UncommittedTransactionKillProbe
{
    [Fact]
    public void RunTheTransaction_ThenKillTheProcess()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_KILL_PROBE_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_KILL_PROBE_SENTINEL");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel))
        {
            return;   // not the child process: nothing to do
        }

        var connection = new SharpCoreDBConnection($"Path={path};Password=kill-tx-password");
        connection.Open();
        using var transaction = connection.BeginTransaction();

        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE acc SET n = 0 WHERE id = 1";
            update.ExecuteNonQuery();
        }

        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO acc (id, n) VALUES (2, 100)";
            insert.ExecuteNonQuery();
        }

        // Read-your-writes inside the transaction, before the process dies: the baseline row plus the new one.
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM acc";
        Assert.Equal(2L, Convert.ToInt64(count.ExecuteScalar()));

        // Everything the transaction wrote is on disk now; the kill comes before the commit — the reporter's scenario.
        File.WriteAllText(sentinel, "reached");
        Process.GetCurrentProcess().Kill();

        // Kill() stops this process; the wait handle only keeps the thread from returning while the kill lands.
        using var halt = new ManualResetEventSlim(false);
        halt.Wait();
    }
}
