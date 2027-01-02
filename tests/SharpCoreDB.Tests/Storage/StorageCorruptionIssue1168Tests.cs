// <copyright file="StorageCorruptionIssue1168Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;

/// <summary>
/// Regression tests for the storage-corruption epic (#1180): competing in-process writers are refused cleanly
/// (#1168, #1171) and a process killed mid-write leaves a reopenable database with the committed rows intact (#1169).
/// </summary>
public sealed class StorageCorruptionIssue1168Tests : IDisposable
{
    private const string Password = "chaos-master-password-123";

    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public StorageCorruptionIssue1168Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Corruption_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static DatabaseConfig Config(bool plaintext) =>
        new() { SqlDialect = SqlDialectKind.Native, NoEncryptMode = plaintext };

    private static void Dispose(IDatabase db) => db.DisposeAsync().AsTask().GetAwaiter().GetResult();

    // #1171: a second read-write handle is rejected cleanly instead of returning stale counts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoubleOpen_SecondReadWriteHandle_IsRejectedAndReopenSeesAllRows(bool plaintext)
    {
        var path = Path.Combine(_root, $"double_{(plaintext ? "plain" : "enc")}.scdb");
        var cfg = Config(plaintext);

        await using (var a = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default))
        {
            a.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            a.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");

            var ex = Assert.Throws<DatabaseInUseException>(
                () => (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default));
            Assert.Contains("already open", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        await using var reopened = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default);
        Assert.Equal(1L, Convert.ToInt64(Assert.Single(reopened.ExecuteQuery("SELECT COUNT(*) FROM t")).Values.First()));
    }

    // #1168: concurrent per-thread handles either run safely one at a time or get a clear lock error; the file
    // must never be left with a checksum mismatch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentPerThreadHandles_DoNotCorruptTheDatabase(bool plaintext)
    {
        var path = Path.Combine(_root, $"concurrent_{(plaintext ? "plain" : "enc")}.scdb");
        var cfg = Config(plaintext);

        await using (var init = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default))
        {
            init.ExecuteSQL("CREATE TABLE c (id INTEGER PRIMARY KEY, v TEXT)");
            for (int i = 1; i <= 50; i++)
            {
                init.ExecuteSQL($"INSERT INTO c (v) VALUES ('seed{i}')");
            }
        }

        int successfulHandles = 0;
        int lockErrors = 0;
        var tasks = Enumerable.Range(0, 8).Select(tid => Task.Run(() =>
        {
            IDatabase? h = null;
            try
            {
                h = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default);
                Interlocked.Increment(ref successfulHandles);
                for (int i = 0; i < 30; i++)
                {
                    h.ExecuteSQL($"INSERT INTO c (v) VALUES ('t{tid}-{i}')");
                    h.ExecuteQuery("SELECT COUNT(*) FROM c");
                }
            }
            catch (DatabaseInUseException)
            {
                Interlocked.Increment(ref lockErrors);
            }
            finally
            {
                if (h is not null)
                {
                    Dispose(h);
                }
            }
        })).ToArray();

        Task.WaitAll(tasks, TimeSpan.FromSeconds(60));

        Assert.True(successfulHandles >= 1, "at least one handle must run");
        Assert.Equal(8, successfulHandles + lockErrors);

        await using var reopen = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default);
        var count = Convert.ToInt64(Assert.Single(reopen.ExecuteQuery("SELECT COUNT(*) FROM c")).Values.First());
        Assert.Equal(50L + (successfulHandles * 30L), count);
    }

    // #1169: killing a writer process mid-write leaves the database reopenable with the committed seed rows intact.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessKilledMidWrite_ReopenPreservesCommittedRows(bool plaintext)
    {
        var path = Path.Combine(_root, $"kill_{(plaintext ? "plain" : "enc")}.scdb");
        var cfg = Config(plaintext);

        await using (var db = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            for (int i = 1; i <= 100; i++)
            {
                db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'seed{i}')");
            }
        }

        var sentinel = Path.Combine(_root, $"probe-ready-{(plaintext ? "plain" : "enc")}.txt");
        var ackPath = Path.Combine(_root, $"probe-ack-{(plaintext ? "plain" : "enc")}.txt");
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~KilledAutocommitWriterProbe");
        startInfo.Environment["SCDB_KILL_1169_PATH"] = path;
        startInfo.Environment["SCDB_KILL_1169_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_KILL_1169_ACK"] = ackPath;
        startInfo.Environment["SCDB_KILL_1169_PLAIN"] = plaintext ? "1" : "0";

        using var child = Process.Start(startInfo)!;
        Assert.True(child.WaitForExit(60_000), "the probe did not end");
        Assert.True(
            File.Exists(sentinel),
            $"the probe never reached its write loop (exit {child.ExitCode}). stderr: {child.StandardError.ReadToEnd()}");
        await Task.Delay(50);

        // Issue #1287: FullSync makes each returned ExecuteSQL statement a durable flush point on single-file
        // storage too. The probe rows that were acknowledged before the kill must therefore survive beside the 100
        // seed rows, and every row must be whole — no longer just "the seed rows are back and the probe rows are lost".
        var acknowledged = File.Exists(ackPath)
            ? File.ReadAllLines(ackPath)
                .Where(line => line.Length > 0)
                .Select(line => line.Split('|', 2))
                .Where(parts => parts.Length == 2)
                .Select(parts => (Id: Convert.ToInt64(parts[0]), Body: parts[1]))
                .ToList()
            : [];
        Assert.NotEmpty(acknowledged);

        await using var reopen = (IDatabase)_factory.Create(path, Password, false, cfg, SecurityConfig.Default);
        var rows = reopen.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
        var actual = rows.ToDictionary(
            row => Convert.ToInt64(row["id"]),
            row => Convert.ToString(row["v"]));

        Assert.True(actual.Count >= 100 + acknowledged.Count);
        for (int i = 1; i <= 100; i++)
        {
            Assert.True(actual.TryGetValue(i, out var seedBody), $"seed row {i} is missing after the kill");
            Assert.Equal($"seed{i}", seedBody);
        }

        foreach (var (id, body) in acknowledged)
        {
            Assert.True(actual.TryGetValue(id, out var acknowledgedBody), $"acknowledged row {id} is missing after the kill");
            Assert.Equal(body, acknowledgedBody);
        }

        foreach (var (id, body) in actual)
        {
            var whole = id <= 100 ? body == $"seed{id}" : body?.StartsWith("w", StringComparison.Ordinal) == true && int.TryParse(body[1..], out _);
            Assert.True(whole, $"row {id} is not whole after the kill: '{body}'");
        }
    }
}

/// <summary>
/// The child half of <see cref="StorageCorruptionIssue1168Tests.ProcessKilledMidWrite_ReopenPreservesCommittedRows"/>:
/// opens the database and writes autocommit rows until the parent kills the process. Without the probe environment
/// variables it is a no-op, so an ordinary run of the suite is unaffected.
/// </summary>
public sealed class KilledAutocommitWriterProbe
{
    [Fact]
    public async Task WriteRowsUntilKilled()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_KILL_1169_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_KILL_1169_SENTINEL");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel))
        {
            return;
        }

        bool plaintext = Environment.GetEnvironmentVariable("SCDB_KILL_1169_PLAIN") == "1";
        var ackPath = Environment.GetEnvironmentVariable("SCDB_KILL_1169_ACK");
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var cfg = new DatabaseConfig { SqlDialect = SqlDialectKind.Native, NoEncryptMode = plaintext };

        await using var db = (IDatabase)factory.Create(path, "chaos-master-password-123", false, cfg, SecurityConfig.Default);
        File.WriteAllText(sentinel, "ready");
        Assert.Equal("ready", File.ReadAllText(sentinel));

        // Keep an autocommit INSERT stream running long enough for the write-behind worker to overwrite the
        // table data block in place, then kill this process hard (the reporter's mid-write kill). Issue #1287: in
        // FullSync each returned ExecuteSQL statement is durable, so record every acknowledged row beside the kill
        // point; the parent compares the acknowledged ids with the rows it finds after reopening.
        using var ackWriter = string.IsNullOrEmpty(ackPath)
            ? null
            : new StreamWriter(new FileStream(ackPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true,
            };
        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < 10 || stopwatch.ElapsedMilliseconds < 500; i++)
        {
            long id = 1000 + i;
            db.ExecuteSQL($"INSERT INTO t (id, v) VALUES ({id}, 'w{i}')");
            ackWriter?.WriteLine($"{id}|w{i}");
        }

        Process.GetCurrentProcess().Kill();
        using var halt = new ManualResetEventSlim(false);
        halt.Wait();
    }
}



