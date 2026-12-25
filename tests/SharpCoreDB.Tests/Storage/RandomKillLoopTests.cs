// <copyright file="RandomKillLoopTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Diagnostics;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #930: the reporter's own loop, in the suite. Each transaction adds 1 to a counter and inserts one log row, and
/// the process kills itself at a random moment 100-600 ms in; after every kill the database is reopened and the
/// invariant checked. The fixed-point kill of <see cref="UncommittedTransactionKillTests"/> cannot find what this
/// finds: a kill before the commit never lands in the gap between a commit that reached the disk and the bookkeeping
/// that remembers it, nor in the middle of the copy of a pre-transaction image.
/// <para>
/// The child half is <see cref="RandomKillLoopProbe"/>: this test host re-run with a filter for that class (it is a
/// no-op in an ordinary run, so the suite is unaffected). Both layouts, several kills each, and a clean transaction
/// afterwards so the database is still usable — not merely readable.
/// </para>
/// </summary>
public sealed class RandomKillLoopTests : IDisposable
{
    private const string Password = "kill-loop-password";
    private const int Kills = 4;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_kill_loop_{Guid.NewGuid():N}");

    public RandomKillLoopTests() => Directory.CreateDirectory(_root);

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
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task TheReportersRandomKillLoop_KeepsTheInvariantOnEveryReopen(string layout)
    {
        string path = Path.Combine(_root, layout == "single-file" ? "bank.scdb" : "bank");
        using (var connection = Open(path))
        {
            Exec(connection, "CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "CREATE TABLE log (id INTEGER PRIMARY KEY, n INTEGER)");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (1, 0)");
        }

        long lastCounter = 0;
        for (int run = 1; run <= Kills; run++)
        {
            RunTheLoopUntilItKillsItself(path, layout, run);
            await Task.Delay(50);   // let the killed process's handles go before the reopen

            using var reopened = Open(path);
            long counter = Scalar(reopened, "SELECT n FROM acc WHERE id = 1");
            long rows = Scalar(reopened, "SELECT COUNT(*) FROM log");

            // The reporter's invariant: one row per committed transaction, never a whole one without the other.
            Assert.Equal(counter, rows);

            // And the stronger one that a kill during a committed transaction's bookkeeping used to break: committed
            // work never disappears.
            Assert.True(counter >= lastCounter, $"run {run}: the counter went backwards, {lastCounter} -> {counter}");
            lastCounter = counter;
        }

        using (var connection = Open(path))
        {
            long counter = Scalar(connection, "SELECT n FROM acc WHERE id = 1");
            Exec(connection, "BEGIN");
            Exec(connection, $"UPDATE acc SET n = {counter + 1} WHERE id = 1");
            Exec(connection, $"INSERT INTO log (id, n) VALUES ({counter + 1}, 1)");
            Exec(connection, "COMMIT");
        }

        using var final = Open(path);
        Assert.Equal(lastCounter + 1, Scalar(final, "SELECT n FROM acc WHERE id = 1"));
        Assert.Equal(lastCounter + 1, Scalar(final, "SELECT COUNT(*) FROM log"));
    }

    private void RunTheLoopUntilItKillsItself(string path, string layout, int run)
    {
        string sentinel = Path.Combine(_root, $"killed-{layout}-{run}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~RandomKillLoopProbe");
        startInfo.Environment["SCDB_KILL_LOOP_PATH"] = path;
        startInfo.Environment["SCDB_KILL_LOOP_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_KILL_LOOP_SEED"] = (930 + run).ToString();

        using var child = Process.Start(startInfo)!;
        string stdout = child.StandardOutput.ReadToEnd();
        string stderr = child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(120_000), "the probe process did not end");
        Assert.True(
            File.Exists(sentinel),
            $"the probe never reached its loop (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");
    }
}

/// <summary>
/// The child half of <see cref="RandomKillLoopTests"/> (issue #930): the reporter's program — a counter, a log row, a
/// kill at a random moment. Without the probe environment variables it is a no-op, so an ordinary run of the suite is
/// unaffected.
/// </summary>
public sealed class RandomKillLoopProbe
{
    [Fact]
    public void RunTheTransactionLoop_ThenKillTheProcess()
    {
        string? path = Environment.GetEnvironmentVariable("SCDB_KILL_LOOP_PATH");
        string? sentinel = Environment.GetEnvironmentVariable("SCDB_KILL_LOOP_SENTINEL");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel))
        {
            return;   // not the child process: nothing to do
        }

        int seed = int.TryParse(Environment.GetEnvironmentVariable("SCDB_KILL_LOOP_SEED"), out int parsed) ? parsed : 930;
        int delay = new Random(seed).Next(100, 600);

        var connection = new SharpCoreDBConnection($"Path={path};Password=kill-loop-password");
        connection.Open();

        long Num(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        void Exec(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        long n = Num("SELECT n FROM acc WHERE id = 1");
        long rows = Num("SELECT COUNT(*) FROM log");
        if (n != rows)
        {
            return;   // the parent's reopen already reported the broken invariant
        }

        File.WriteAllText(sentinel, "reached");
        Assert.True(File.Exists(sentinel), "the probe could not write its sentinel");

        // The random kill: a timer instead of a sleeping thread, so the loop starts immediately and the process dies
        // at an arbitrary moment inside it.
        using var killTimer = new Timer(
            static _ => Process.GetCurrentProcess().Kill(),
            null,
            delay,
            Timeout.Infinite);

        while (true)   // each transaction adds 1 to the counter and one log row
        {
            n++;
            Exec("BEGIN");
            Exec($"UPDATE acc SET n = {n} WHERE id = 1");
            Exec($"INSERT INTO log (id, n) VALUES ({n}, 1)");
            Exec("COMMIT");
        }
    }
}
