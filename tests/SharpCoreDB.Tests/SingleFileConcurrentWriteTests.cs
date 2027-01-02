// <copyright file="SingleFileConcurrentWriteTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #909: twenty connections upserting the same row in a single-file database left <c>SUM(n)</c> between 2 and 16
/// of 20, without an error. <c>INSERT … ON CONFLICT DO UPDATE</c> reads the conflicting row, computes
/// <c>SET n = n + EXCLUDED.n</c> and writes it back in three calls into the table, and the single-file layout had no
/// statement-level lock: the only lock was the per-table one, taken per call. The directory layout serialises each
/// statement on its per-database WAL lock and always answered 20.
/// <para>
/// <c>SingleFileDatabase</c> now holds a per-database statement lock for the whole of <c>ExecuteSQL</c>
/// (<c>_statementLock</c>, reentrant), so a statement is one critical section however many calls into the table it
/// makes. These are the reporter's own case: one ADO.NET connection per task, the same upsert, a fresh database per
/// iteration.
/// </para>
/// </summary>
public sealed class SingleFileConcurrentWriteTests : IDisposable
{
    private const int Tasks = 20;
    private const string Password = "concurrency-password";

    private readonly string _root;

    public SingleFileConcurrentWriteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_ConcurrentSingleFile_{Guid.NewGuid():N}");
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
        catch
        {
            // best effort
        }
    }

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"upsert_{Guid.NewGuid():N}.scdb" : $"upsert_{Guid.NewGuid():N}");

    private static string ConnectionString(string path) => $"Data Source={path};Password={Password}";

    private static void Execute(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static string Scalar(string path, string sql)
    {
        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        using var command = new SharpCoreDBCommand(sql, connection);
        var value = command.ExecuteScalar();
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
    }

    private static string CreateDatabase(string path, string tableDdl)
    {
        if (!path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(path);
        }

        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        Execute(connection, tableDdl);
        return path;
    }

    private static Task RunAllAsync(string path, string sql, int tasks) =>
        Task.WhenAll(Enumerable.Range(0, tasks).Select(_ => Task.Run(() =>
        {
            using var connection = new SharpCoreDBConnection(ConnectionString(path));
            connection.Open();
            Execute(connection, sql);
        })));

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ConcurrentUpserts_OnOneRow_KeepEveryUpdate(string mode)
    {
        // Five fresh databases per layout, as the reporter ran ten: an unsequenced race passes sometimes.
        for (int run = 0; run < 5; run++)
        {
            var path = CreateDatabase(NewPath(mode), "CREATE TABLE u (k INTEGER PRIMARY KEY, n INTEGER)");

            await RunAllAsync(
                path,
                "INSERT INTO u (k, n) VALUES (1, 1) ON CONFLICT (k) DO UPDATE SET n = u.n + EXCLUDED.n",
                Tasks);

            Assert.Equal("20", Scalar(path, "SELECT SUM(n) FROM u"));
        }
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ConcurrentInserts_OfDistinctKeys_KeepEveryRow(string mode)
    {
        // The reporter's second observation: plain INSERTs of distinct keys sometimes left 14 or 19 rows of 20.
        var path = CreateDatabase(NewPath(mode), "CREATE TABLE v (k INTEGER PRIMARY KEY, n INTEGER)");

        await Task.WhenAll(Enumerable.Range(1, Tasks).Select(i => Task.Run(() =>
        {
            using var connection = new SharpCoreDBConnection(ConnectionString(path));
            connection.Open();
            Execute(connection, $"INSERT INTO v (k, n) VALUES ({i}, {i})");
        })));

        Assert.Equal("20", Scalar(path, "SELECT COUNT(*) FROM v"));
        Assert.Equal("210", Scalar(path, "SELECT SUM(n) FROM v"));
    }

    [Fact]
    public async Task ConcurrentAutoIncrementInserts_WithProviderFlushes_KeepCatalogValid()
    {
        var path = CreateDatabase(NewPath("single-file"), "CREATE TABLE ai (id INTEGER PRIMARY KEY AUTOINCREMENT, n INTEGER)");
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = Enumerable.Range(0, Tasks).Select(worker => Task.Run(async () =>
        {
            using var connection = new SharpCoreDBConnection(ConnectionString(path));
            connection.Open();
            await start.Task;
            for (int i = 0; i < 10; i++)
            {
                Execute(connection, $"INSERT INTO ai (n) VALUES ({worker * 10 + i})");
            }
        })).ToArray();

        start.SetResult(true);
        await Task.WhenAll(workers);

        Assert.Equal("200", Scalar(path, "SELECT COUNT(*) FROM ai"));
        Assert.Equal("19900", Scalar(path, "SELECT SUM(n) FROM ai"));
    }

    [Fact]
    public void Flush_WaitsForStatementLock_BeforeTouchingSharedTablesAndCatalog()
    {
        var path = CreateDatabase(NewPath("single-file"), "CREATE TABLE f (id INTEGER PRIMARY KEY AUTOINCREMENT, n INTEGER)");
        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        Execute(connection, "INSERT INTO f (n) VALUES (1)");

        var db = connection.DbInstance!;
        var lockField = db.GetType().GetField("_statementLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        var gate = (Lock)lockField!.GetValue(db)!;

        var started = new ManualResetEventSlim();
        Task flush;
        gate.Enter();
        try
        {
            flush = Task.Run(() =>
            {
                started.Set();
                db.Flush();
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Thread.Sleep(250);
            Assert.False(flush.IsCompleted, "Flush must serialize with statements before touching shared tables and catalog.");
        }
        finally
        {
            gate.Exit();
        }

        Assert.True(flush.Wait(TimeSpan.FromSeconds(10)));
    }
}
