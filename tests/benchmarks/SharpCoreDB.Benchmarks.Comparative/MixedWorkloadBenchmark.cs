// <copyright file="MixedWorkloadBenchmark.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;

namespace SharpCoreDB.Benchmarks.Comparative;

/// <summary>
/// Spec 019 T026 (#1139): reproducible mixed 70% read / 20% update / 10% delete workload on the fair-PK
/// product-default shape (encrypted SharpCoreDB, plaintext SQLite measurement-only) with one transaction per rep
/// on both arms. Run with <c>--mixed</c>; optional env <c>SHARPCOREDB_MIXED_ROWS</c> (default 500),
/// <c>SHARPCOREDB_MIXED_OPS</c> (default 2000 per rep), <c>SHARPCOREDB_BENCH_REPS</c> (default 3).
/// Archives JSON under tests/benchmarks/SharpCoreDB.Benchmarks.Comparative/results/mixed_workload_*.json.
/// </summary>
internal static class MixedWorkloadBenchmark
{
    private static readonly int[] Weights = [70, 20, 10]; // Read, Update, Delete

    public static void Run()
    {
        int rows = ReadEnvInt("SHARPCOREDB_MIXED_ROWS", 500);
        int opsPerRep = Math.Max(10, ReadEnvInt("SHARPCOREDB_MIXED_OPS", 2000) / 10 * 10);
        int reps = Math.Max(1, ReadEnvInt("SHARPCOREDB_BENCH_REPS", 3));

        string baseDir = Environment.GetEnvironmentVariable("SHARPCOREDB_BENCH_TEMP") ?? Path.GetTempPath();
        Directory.CreateDirectory(baseDir);
        string runDir = Path.Combine(baseDir, "mixed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);

        Console.WriteLine($"MIXED workload: {Weights[0]}% read / {Weights[1]}% update / {Weights[2]}% delete, rows={rows}, ops/rep={opsPerRep}, reps={reps}");
        Console.WriteLine("Arms: SharpCoreDB (encrypted product default) vs SQLite (plaintext, measurement-only); one transaction per rep.");

        using var counterListener = new CounterListener();

        // Warm up JIT/plan caches without recording.
        RunRep(runDir, "warmup", rows, opsPerRep, out _);
        _ = RunSqlite(Path.Combine(runDir, "warmup_sqlite.db"), rows, opsPerRep);

        var sharpPerRep = new List<double>(reps);
        var sqlitePerRep = new List<double>(reps);
        var perRepLog = new List<object>();
        for (int rep = 1; rep <= reps; rep++)
        {
            RunRep(runDir, $"sharp_{rep}", rows, opsPerRep, out double sharpOps);
            RunRep(runDir, $"sqlite_{rep}", rows, opsPerRep, out double sqliteOps);
            sharpPerRep.Add(sharpOps);
            sqlitePerRep.Add(sqliteOps);
            double ratio = sharpOps / sqliteOps;
            perRepLog.Add(new Dictionary<string, object>
            {
                ["Rep"] = rep,
                ["SharpCoreDBOpsPerSec"] = sharpOps,
                ["SqliteOpsPerSec"] = sqliteOps,
                ["RatioSharpToSqlite"] = ratio,
            });
            Console.WriteLine($"rep {rep}/{reps}: Sharp={sharpOps:N0} ops/s  SQLite={sqliteOps:N0} ops/s  ratio={ratio:F3}x");
        }

        var counters = counterListener.Snapshot();
        try { Directory.Delete(runDir, true); } catch { /* best effort */ }

        sharpPerRep.Sort();
        sqlitePerRep.Sort();
        double medianRatio = Median(sharpPerRep) / Median(sqlitePerRep);
        var payload = new Dictionary<string, object>
        {
            ["Workload"] = new Dictionary<string, object>
            {
                ["ReadPercent"] = Weights[0],
                ["UpdatePercent"] = Weights[1],
                ["DeletePercent"] = Weights[2],
                ["Rows"] = rows,
                ["OpsPerRep"] = opsPerRep,
                ["WarmupRuns"] = 1,
                ["Reps"] = reps,
                ["Concurrency"] = 1,
                ["TransactionMode"] = "one storage transaction per rep on both arms; flush/commit included in timing",
                ["SharpArm"] = "encrypted product default (DatabaseFactory default config)",
                ["SqliteArm"] = "plaintext Microsoft.Data.Sqlite, measurement-only same-run reference",
            },
            ["SharpCoreDB"] = new Dictionary<string, object>
            {
                ["MedianOpsPerSec"] = Median(sharpPerRep),
                ["MinOpsPerSec"] = sharpPerRep[0],
                ["MaxOpsPerSec"] = sharpPerRep[^1],
                ["PerRep"] = sharpPerRep,
            },
            ["Sqlite"] = new Dictionary<string, object>
            {
                ["MedianOpsPerSec"] = Median(sqlitePerRep),
                ["MinOpsPerSec"] = sqlitePerRep[0],
                ["MaxOpsPerSec"] = sqlitePerRep[^1],
                ["PerRep"] = sqlitePerRep,
            },
            ["MedianRatioSharpToSqlite"] = medianRatio,
            ["EventCounters"] = counters,
            ["EventCountersNote"] = "Approximate increments observed by an in-process EventListener polling the SharpCoreDB EventSource during the recorded reps (0.25s interval); also collectable out-of-process with dotnet-counters.",
            ["PerRepResults"] = perRepLog,
            ["Environment"] = new Dictionary<string, object>
            {
                ["Machine"] = Environment.MachineName,
                ["OS"] = Environment.OSVersion.ToString(),
                ["Processors"] = Environment.ProcessorCount,
                ["Runtime"] = Environment.Version.ToString(),
                ["Architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                ["TimestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            },
        };

        string resultsDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "results");
        Directory.CreateDirectory(resultsDir);
        string path = Path.Combine(resultsDir, $"mixed_workload_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"\nMixed 70R/20U/10D median ratio SharpCoreDB/SQLite: {medianRatio:F3}x");
        Console.WriteLine($"Results saved to: {path}");
    }

    private sealed class CounterListener : EventListener
    {
        private static readonly List<EventSource> PendingSources = [];
        private readonly Dictionary<string, double> totals = new(StringComparer.Ordinal);
        private bool constructed;

        public CounterListener()
        {
            constructed = true;
            lock (PendingSources)
            {
                foreach (var source in PendingSources)
                {
                    EnableSharpSource(source);
                }
                PendingSources.Clear();
            }
        }

        private void EnableSharpSource(EventSource eventSource) =>
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "0.2" });

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name != "SharpCoreDB")
            {
                return;
            }

            if (!constructed)
            {
                // EventListener's base constructor invokes OnEventSourceCreated before instance fields exist and
                // EnableEvents during construction does not stick; enable it from the constructor body instead.
                lock (PendingSources)
                {
                    PendingSources.Add(eventSource);
                }

                return;
            }

            EnableSharpSource(eventSource);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != "EventCounters" || eventData.Payload is not { Count: > 0 })
            {
                return;
            }

            object? payloadObject = eventData.Payload[0];
            string? name;
            object? raw;
            if (payloadObject is IDictionary<string, object?> payload)
            {
                payload.TryGetValue("Name", out object? nameObject);
                name = nameObject as string;
                if (!payload.TryGetValue("Increment", out raw) || raw is null)
                {
                    payload.TryGetValue("Mean", out raw);
                }
            }
            else if (payloadObject is IDictionary<string, object> legacy)
            {
                legacy.TryGetValue("Name", out object? nameObject);
                name = nameObject as string;
                if (!legacy.TryGetValue("Increment", out raw) || raw is null)
                {
                    legacy.TryGetValue("Mean", out raw);
                }
            }
            else
            {
                return;
            }

            if (name is null)
            {
                return;
            }

            double value = raw is null ? 0 : Convert.ToDouble(raw, CultureInfo.InvariantCulture);

            lock (totals)
            {
                totals[name] = totals.GetValueOrDefault(name) + value;
            }
        }

        public Dictionary<string, double> Snapshot()
        {
            lock (totals)
            {
                return new Dictionary<string, double>(totals, StringComparer.Ordinal);
            }
        }
    }

    private static int ReadEnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;

    private static double Median(List<double> sorted) => sorted[sorted.Count / 2];

    private static void RunRep(string dir, string tag, int rows, int opsPerRep, out double opsPerSec)
    {
        bool isSqlite = tag.StartsWith("sqlite", StringComparison.Ordinal);
        if (isSqlite)
        {
            string path = Path.Combine(dir, tag + ".db");
            opsPerSec = RunSqlite(path, rows, opsPerRep);
            return;
        }

        string scdbPath = Path.Combine(dir, tag);
        opsPerSec = RunSharp(scdbPath, rows, opsPerRep);
    }

    private static Dictionary<string, object> SeedRow(long id) => new()
    {
        ["id"] = id,
        ["name"] = $"User{id % 10000:D4}",
        ["score"] = id * 0.25,
        ["grp"] = id % 10,
    };

    private static string UpdatedName(long cycle, int u, long id)
    {
        string text = $"U{cycle % 100:D2}{u}{id % 10000:D4}";
        return text.Length == 8 ? text : text[..8];
    }

    private static double RunSharp(string dbDir, int rows, int opsPerRep)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        using var db = (Database)factory.Create(dbDir, "pw");
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, grp INTEGER NOT NULL)");
        var seed = new List<Dictionary<string, object>>(rows);
        for (int i = 1; i <= rows; i++) seed.Add(SeedRow(i));
        db.InsertBatch("items", seed);
        db.Flush();

        var readParams = new Dictionary<string, object?> { ["@id"] = 1L };
        var updateParams = new Dictionary<string, object?> { ["@name"] = "U0000000", ["@score"] = 1.0, ["@id"] = 1L };
        var deleteParams = new Dictionary<string, object?> { ["@id"] = 1L };

        db.BeginStorageTransactionOnly();
        var sw = Stopwatch.StartNew();
        int cycles = opsPerRep / 10;
        for (int cycle = 0; cycle < cycles; cycle++)
        {
            for (int k = 0; k < 7; k++)
            {
                long id = 1 + ((cycle * 13L + k * 17L) % rows);
                readParams["@id"] = id;
                _ = db.ExecuteQuery("SELECT * FROM items WHERE id = @id", readParams);
            }

            for (int u = 0; u < 2; u++)
            {
                long id = 1 + ((cycle * 41L + u * 53L) % rows);
                updateParams["@id"] = id;
                updateParams["@name"] = UpdatedName(cycle, u, id);
                updateParams["@score"] = id * 0.5;
                db.ExecuteSQL("UPDATE items SET name = @name, score = @score WHERE id = @id", updateParams);
            }

            long delId = 1 + ((cycle * 37L) % rows);
            deleteParams["@id"] = delId;
            db.ExecuteSQL("DELETE FROM items WHERE id = @id", deleteParams);
        }

        db.CommitStorageTransaction();
        sw.Stop();
        db.Dispose();
        return (cycles * 10) / sw.Elapsed.TotalSeconds;
    }

    private static double RunSqlite(string path, int rows, int opsPerRep)
    {
        SQLitePCL.Batteries_V2.Init();
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, grp INTEGER NOT NULL)";
            create.ExecuteNonQuery();
        }

        using (var seedTx = conn.BeginTransaction())
        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = seedTx;
            insert.CommandText = "INSERT INTO items (id, name, score, grp) VALUES ($id, $name, $score, $grp)";
            var pId = insert.CreateParameter(); pId.ParameterName = "$id"; insert.Parameters.Add(pId);
            var pName = insert.CreateParameter(); pName.ParameterName = "$name"; insert.Parameters.Add(pName);
            var pScore = insert.CreateParameter(); pScore.ParameterName = "$score"; insert.Parameters.Add(pScore);
            var pGrp = insert.CreateParameter(); pGrp.ParameterName = "$grp"; insert.Parameters.Add(pGrp);
            for (int i = 1; i <= rows; i++)
            {
                pId.Value = i;
                pName.Value = $"User{i % 10000:D4}";
                pScore.Value = i * 0.25;
                pGrp.Value = i % 10;
                insert.ExecuteNonQuery();
            }
            seedTx.Commit();
        }

        using var tx = conn.BeginTransaction();
        using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT id, name, score, grp FROM items WHERE id = $id";
        var rId = read.CreateParameter(); rId.ParameterName = "$id"; read.Parameters.Add(rId);

        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE items SET name = $name, score = $score WHERE id = $id";
        var uName = update.CreateParameter(); uName.ParameterName = "$name"; update.Parameters.Add(uName);
        var uScore = update.CreateParameter(); uScore.ParameterName = "$score"; update.Parameters.Add(uScore);
        var uId = update.CreateParameter(); uId.ParameterName = "$id"; update.Parameters.Add(uId);

        using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM items WHERE id = $id";
        var dId = delete.CreateParameter(); dId.ParameterName = "$id"; delete.Parameters.Add(dId);

        var sw = Stopwatch.StartNew();
        int cycles = opsPerRep / 10;
        for (int cycle = 0; cycle < cycles; cycle++)
        {
            for (int k = 0; k < 7; k++)
            {
                long id = 1 + ((cycle * 13L + k * 17L) % rows);
                rId.Value = id;
                using var reader = read.ExecuteReader();
                while (reader.Read()) { _ = reader.GetInt64(0); }
            }

            for (int u = 0; u < 2; u++)
            {
                long id = 1 + ((cycle * 41L + u * 53L) % rows);
                uId.Value = id;
                uName.Value = UpdatedName(cycle, u, id);
                uScore.Value = id * 0.5;
                update.ExecuteNonQuery();
            }

            long delId = 1 + ((cycle * 37L) % rows);
            dId.Value = delId;
            delete.ExecuteNonQuery();
        }

        tx.Commit();
        sw.Stop();
        return (cycles * 10) / sw.Elapsed.TotalSeconds;
    }
}
