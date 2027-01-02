// <copyright file="SingleFileFullSyncDurabilityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;

/// <summary>
/// Issue #1287: on single-file storage a write made with <c>ExecuteSQL</c> outside a transaction was lost when the
/// process was killed before <c>Flush()</c>, a transaction commit or a clean close, even with
/// <c>WalDurabilityMode = FullSync</c>. Directory storage kept every row in the same test.
/// <para>
/// The fix makes a statement outside a transaction a durable flush point in <c>FullSync</c> on single-file storage,
/// matching directory storage. <c>Async</c> keeps the existing write-behind behaviour: the database opens cleanly
/// and every row it holds is whole, but acknowledged statements may be missing after a kill.
/// </para>
/// <para>
/// The child half is <see cref="SingleFileFullSyncKillProbe"/>: the test host re-run with a filter for that class,
/// which kills its own process (without disposing the database) and is a no-op in an ordinary suite run.
/// </para>
/// </summary>
public sealed class SingleFileFullSyncDurabilityTests : IDisposable
{
    private const string Password = "durability-kill-1287-password";

    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public SingleFileFullSyncDurabilityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Durability1287_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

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
        catch (UnauthorizedAccessException)
        {
            // a killed child's handle may still be closing; temp cleanup is best-effort
        }
    }

    private static DatabaseConfig Config(bool plaintext) => new()
    {
        SqlDialect = SqlDialectKind.Native,
        NoEncryptMode = plaintext,
        WalDurabilityMode = DurabilityMode.FullSync,
    };

    private string NewPath(string layout, string name)
    {
        var directory = Path.Combine(_root, $"{name}_{layout}");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, layout == "single-file" ? "db.scdb" : "db");
    }

    private IDatabase Create(string path, DatabaseConfig config) =>
        (IDatabase)_factory.Create(path, Password, false, config, null);

    private static void DisposeDatabase(IDatabase database) =>
        database.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static object? Scalar(IDatabase database, string sql) =>
        Assert.Single(database.ExecuteQuery(sql)).Values.First();

    private static long Count(IDatabase database) =>
        Convert.ToInt64(Scalar(database, "SELECT COUNT(*) FROM t"), CultureInfo.InvariantCulture);

    /// <summary>
    /// Opens the database after a killed child. The OS releases the child's file lock asynchronously on Windows, so
    /// a short retry on the one-writer lock keeps the test deterministic.
    /// </summary>
    private IDatabase Reopen(string path, DatabaseConfig config)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            try
            {
                return Create(path, config);
            }
            catch (Exception ex) when (ex is (DatabaseInUseException or IOException) && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string RunKillProbe(
        string mode,
        string layout,
        string path,
        bool plaintext,
        string ackPath = "")
    {
        var sentinel = Path.Combine(Path.GetDirectoryName(path)!, $"sentinel-{mode}-{layout}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~SingleFileFullSyncKillProbe");
        startInfo.Environment["SCDB_1287_MODE"] = mode;
        startInfo.Environment["SCDB_1287_LAYOUT"] = layout;
        startInfo.Environment["SCDB_1287_PATH"] = path;
        startInfo.Environment["SCDB_1287_PLAIN"] = plaintext ? "1" : "0";
        startInfo.Environment["SCDB_1287_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_1287_ACK"] = ackPath;

        using var child = Process.Start(startInfo)!;
        var stdout = child.StandardOutput.ReadToEnd();
        var stderr = child.StandardError.ReadToEnd();
        if (!child.WaitForExit(120_000))
        {
            try { child.Kill(entireProcessTree: true); } catch { /* best effort */ }
            Assert.Fail($"the kill probe '{mode}' did not end within 120 s");
        }

        Assert.True(
            File.Exists(sentinel),
            $"the kill probe '{mode}' ({layout}) did not reach its kill point (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");
        return sentinel;
    }

    // #1287: the reporter's own program — CREATE TABLE, 100 ExecuteSQL INSERTs, then Process.Kill() — on both layouts,
    // encrypted (the reporter's path) and plaintext. Every acknowledged row must be present and whole after reopen.
    [Theory]
    [InlineData("single-file", false)]
    [InlineData("single-file", true)]
    [InlineData("directory", false)]
    [InlineData("directory", true)]
    public async Task ExecuteSql_FullSync_ProcessKilledAfterStatements_ReopenKeepsEveryRow(string layout, bool plaintext)
    {
        var path = NewPath(layout, $"report_{plaintext.ToString().ToLowerInvariant()}");
        var config = Config(plaintext);

        RunKillProbe("insert", layout, path, plaintext);

        await using var reopened = Reopen(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, body FROM t ORDER BY id");
        Assert.Equal(100, rows.Count);
        for (int i = 1; i <= 100; i++)
        {
            var row = rows[i - 1];
            Assert.Equal((long)i, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
            Assert.Equal($"row {i}", Convert.ToString(row["body"], CultureInfo.InvariantCulture));
        }
    }

    // #1287: the reporter also tried ExecuteSQL, then an idle period before the kill — every row was lost because the
    // write-behind worker/registry timer had written the pages but the implicit undo log still rewound them. In
    // FullSync each statement is already a flush point, so an idle period cannot undo acknowledged rows.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteSql_FullSync_ProcessKilledAfterIdle_ReopenKeepsEveryRow(bool plaintext)
    {
        var path = NewPath("single-file", $"idle_{plaintext.ToString().ToLowerInvariant()}");
        var config = Config(plaintext);

        RunKillProbe("insert-idle", "single-file", path, plaintext);

        await using var reopened = Reopen(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, body FROM t ORDER BY id");
        Assert.Equal(100, rows.Count);
        for (int i = 1; i <= 100; i++)
        {
            var row = rows[i - 1];
            Assert.Equal((long)i, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
            Assert.Equal($"row {i}", Convert.ToString(row["body"], CultureInfo.InvariantCulture));
        }
    }

    // #1287: the async overload is part of the reporter's matrix and lost the rows too.
    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ExecuteSqlAsync_FullSync_ProcessKilledAfterStatements_ReopenKeepsEveryRow(string layout)
    {
        var path = NewPath(layout, "async");
        var config = Config(plaintext: false);

        RunKillProbe("async-insert", layout, path, plaintext: false);

        await using var reopened = Reopen(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, body FROM t ORDER BY id");
        Assert.Equal(25, rows.Count);
        for (int i = 1; i <= 25; i++)
        {
            var row = rows[i - 1];
            Assert.Equal((long)i, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
            Assert.Equal($"row {i}", Convert.ToString(row["body"], CultureInfo.InvariantCulture));
        }
    }

    // #1287: UPDATE and DELETE issued with ExecuteSQL on rows that were already durably flushed used to be undone by
    // the reopen's undo-log replay. They must stick after a kill, just like an INSERT.
    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ExecuteSql_FullSync_UpdateAndDelete_ProcessKilledAfterStatements_KeepChanges(string layout)
    {
        var path = NewPath(layout, "mutate");
        var config = Config(plaintext: false);

        await using (var seed = Create(path, config))
        {
            seed.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            for (int i = 1; i <= 5; i++)
            {
                seed.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'row {i}')");
            }
        }

        RunKillProbe("mutate", layout, path, plaintext: false);

        await using var reopened = Reopen(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, body FROM t ORDER BY id");
        Assert.Equal(4, rows.Count);
        Assert.Equal("row 1", Convert.ToString(rows[0]["body"], CultureInfo.InvariantCulture));
        Assert.Equal("updated 2", Convert.ToString(rows[1]["body"], CultureInfo.InvariantCulture));
        Assert.Equal("row 3", Convert.ToString(rows[2]["body"], CultureInfo.InvariantCulture));
        Assert.Equal("row 5", Convert.ToString(rows[3]["body"], CultureInfo.InvariantCulture));
    }

    // #1287 acceptance: after a kill at an arbitrary moment, every acknowledged id is present exactly once with its
    // whole body, the database opens without recovery errors, and every row that is present is whole (I1 + I2).
    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task AcknowledgedIds_FullSync_ProcessKilledMidStream_AreAllPresentAndWhole(string layout)
    {
        var path = NewPath(layout, "ack");
        var ackPath = Path.Combine(Path.GetDirectoryName(path)!, "acknowledged.txt");
        var config = Config(plaintext: false);

        await using (var seed = Create(path, config))
        {
            seed.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
        }

        var sentinel = Path.Combine(Path.GetDirectoryName(path)!, $"sentinel-ack-{layout}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~SingleFileFullSyncKillProbe");
        startInfo.Environment["SCDB_1287_MODE"] = "ack-loop";
        startInfo.Environment["SCDB_1287_LAYOUT"] = layout;
        startInfo.Environment["SCDB_1287_PATH"] = path;
        startInfo.Environment["SCDB_1287_PLAIN"] = "0";
        startInfo.Environment["SCDB_1287_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_1287_ACK"] = ackPath;

        using var child = Process.Start(startInfo)!;
        var stdoutTask = child.StandardOutput.ReadToEndAsync();
        var stderrTask = child.StandardError.ReadToEndAsync();

        // Wait until at least one write has returned and been acknowledged, then kill at an arbitrary point in the
        // stream (the delay varies with the run's timing, so the kill lands between and inside flushes).
        var waitDeadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(ackPath) || new FileInfo(ackPath).Length == 0)
        {
            if (child.HasExited)
            {
                Assert.Fail($"the ack-loop probe exited early (exit {child.ExitCode}). stderr: {stderrTask.GetAwaiter().GetResult()}");
            }

            Assert.True(DateTime.UtcNow < waitDeadline, "the ack-loop probe never acknowledged a row");
            Thread.Sleep(20);
        }

        var random = new Random(1287);
        Thread.Sleep(random.Next(120, 360));
        child.Kill(entireProcessTree: true);
        child.WaitForExit(120_000);
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        Assert.True(
            File.Exists(sentinel),
            $"the ack-loop probe never entered its loop (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");

        var acknowledged = new List<(long Id, string Body)>();
        foreach (var line in File.ReadAllLines(ackPath))
        {
            var separator = line.IndexOf('|', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            acknowledged.Add((
                long.Parse(line[..separator], CultureInfo.InvariantCulture),
                line[(separator + 1)..]));
        }

        Assert.NotEmpty(acknowledged);

        await using var reopened = Reopen(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, body FROM t ORDER BY id");
        var actual = rows.ToDictionary(
            row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture),
            row => Convert.ToString(row["body"], CultureInfo.InvariantCulture));

        foreach (var (id, body) in acknowledged)
        {
            Assert.True(actual.ContainsKey(id), $"acknowledged row {id} is missing after reopen ({layout})");
            Assert.Equal(body, actual[id]);
        }

        // I2: every row the reopened database holds is whole — no torn or unexpected row.
        foreach (var (id, body) in actual)
        {
            Assert.Equal($"row {id}", body);
        }
    }
}

/// <summary>
/// The child half of <see cref="SingleFileFullSyncDurabilityTests"/> (issue #1287): opens the database, performs the
/// scenario named by <c>SCDB_1287_MODE</c>, leaves the sentinel that proves it reached the kill point, and kills its
/// own process without flushing or disposing. Without the probe environment variable it is a no-op, so an ordinary
/// run of the suite is unaffected.
/// </summary>
public sealed class SingleFileFullSyncKillProbe
{
    private const string Password = "durability-kill-1287-password";

    [Fact]
    public void RunTheScenario_ThenKillTheProcess()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_1287_PATH");
        var mode = Environment.GetEnvironmentVariable("SCDB_1287_MODE");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_1287_SENTINEL");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(sentinel))
        {
            return;   // not the child process: nothing to do
        }

        bool plaintext = Environment.GetEnvironmentVariable("SCDB_1287_PLAIN") == "1";
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var config = new DatabaseConfig
        {
            SqlDialect = SqlDialectKind.Native,
            NoEncryptMode = plaintext,
            WalDurabilityMode = DurabilityMode.FullSync,
        };

        var db = (IDatabase)factory.Create(path, Password, false, config, null);

        switch (mode)
        {
            case "insert":
                db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
                for (int i = 1; i <= 100; i++)
                {
                    db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'row {i}')");
                }
                break;

            case "insert-idle":
                db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
                for (int i = 1; i <= 100; i++)
                {
                    db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'row {i}')");
                }

                Thread.Sleep(800);
                break;

            case "async-insert":
                db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
                for (int i = 1; i <= 25; i++)
                {
                    db.ExecuteSQLAsync($"INSERT INTO t VALUES ({i}, 'row {i}')").GetAwaiter().GetResult();
                }
                break;

            case "mutate":
                db.ExecuteSQL("UPDATE t SET body = 'updated 2' WHERE id = 2");
                db.ExecuteSQL("DELETE FROM t WHERE id = 4");
                break;

            case "ack-loop":
                var ackPath = Environment.GetEnvironmentVariable("SCDB_1287_ACK");
                Assert.False(string.IsNullOrEmpty(ackPath));
                using (var ack = new StreamWriter(
                    new FileStream(ackPath!, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0),
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    ack.AutoFlush = true;
                    File.WriteAllText(sentinel, "reached");
                    for (long id = 1; id <= 100_000; id++)
                    {
                        var body = $"row {id}";
                        db.ExecuteSQL($"INSERT INTO t VALUES ({id}, '{body}')");
                        ack.WriteLine($"{id}|{body}");
                    }
                }
                break;

            default:
                throw new InvalidOperationException($"Unknown probe mode '{mode}'.");
        }

        File.WriteAllText(sentinel, "reached");
        Process.GetCurrentProcess().Kill();

        // Kill() stops this process; the wait handle only keeps the thread from returning while the kill lands.
        using var halt = new ManualResetEventSlim(false);
        halt.Wait();
    }
}
