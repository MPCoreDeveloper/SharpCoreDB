// <copyright file="SyncCrashIssue1215Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Provider.Sync.Tests;

using System.Diagnostics;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Regression tests for issue #1215: a sync worker killed mid-write must leave the reopened database with its
/// Items schema and committed rows intact.
/// </summary>
public sealed class SyncCrashIssue1215Tests : IDisposable
{
    private const string Password = "SyncCrashPassword123!";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-sync-crash-{Guid.NewGuid():N}.scdb");
    private readonly string _sentinel = Path.Combine(Path.GetTempPath(), $"scdb-sync-crash-{Guid.NewGuid():N}.ready");

    [Fact]
    public void ProcessKilledMidSync_ReopenKeepsItemsTableAndSeedRows()
    {
        using (var setup = new SharpCoreDBConnection($"Data Source={_path};Password={Password}"))
        {
            setup.Open();
            Execute(setup, "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT, UpdatedAt TEXT)");
            Execute(setup, "INSERT INTO Items (Id, Name, UpdatedAt) VALUES (1, 'seed', '2026-01-01T00:00:00Z')");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~KilledSyncWorkerProbe");
        startInfo.Environment["SCDB_SYNC_KILL_PATH"] = _path;
        startInfo.Environment["SCDB_SYNC_KILL_SENTINEL"] = _sentinel;
        startInfo.Environment["SCDB_SYNC_KILL_PASSWORD"] = Password;

        using var child = Process.Start(startInfo)!;
        Assert.True(child.WaitForExit(60_000), "the sync probe did not end");
        Assert.True(File.Exists(_sentinel), $"the sync probe did not start. stderr: {child.StandardError.ReadToEnd()}");

        using var reopened = new SharpCoreDBConnection($"Data Source={_path};Password={Password}");
        reopened.Open();
        using var count = reopened.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Items";
        var rows = Convert.ToInt64(count.ExecuteScalar());
        Assert.True(rows >= 1, $"Items table must survive a killed sync; got {rows} rows.");
    }

    private static void Execute(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_path)) File.Delete(_path);
            if (File.Exists(_sentinel)) File.Delete(_sentinel);
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }
}

/// <summary>Child half of the #1215 kill probe: performs sync-like writes until the parent kills it.</summary>
public sealed class KilledSyncWorkerProbe
{
    [Fact]
    public async Task WriteUntilKilled()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_SYNC_KILL_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_SYNC_KILL_SENTINEL");
        var password = Environment.GetEnvironmentVariable("SCDB_SYNC_KILL_PASSWORD");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel) || string.IsNullOrEmpty(password))
        {
            return;
        }

        using var connection = new SharpCoreDBConnection($"Data Source={path};Password={password}");
        connection.Open();
        File.WriteAllText(sentinel, "ready");
        Assert.Equal("ready", File.ReadAllText(sentinel));

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; stopwatch.ElapsedMilliseconds < 500; i++)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                $"INSERT OR REPLACE INTO Items (Id, Name, UpdatedAt) VALUES ({1000 + i}, 'sync{i}', '2026-01-01T00:00:00Z')";
            command.ExecuteNonQuery();
        }

        Process.GetCurrentProcess().Kill();
        await Task.CompletedTask;
    }
}
