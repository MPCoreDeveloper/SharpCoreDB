// <copyright file="SlotReuseBenchmark.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Benchmarks.Comparative;

/// <summary>
/// Feature 026 (#1262/#1264): paired self-comparison for opt-in DELETE slot reuse, with SQLite as an external
/// reference and an optional PageBased arm. Run with <c>--slot-reuse</c>.
/// </summary>
internal static class SlotReuseBenchmark
{
    private const string TableSql = "CREATE TABLE items (id INTEGER PRIMARY KEY, val TEXT)";
    private const string PageBasedTableSql = "CREATE TABLE items (id INTEGER PRIMARY KEY, val TEXT) STORAGE = PAGE_BASED";

    private sealed record ArmResult(string Name, double OpsPerSec, long InitialBytes, long FinalBytes, long Rows);

    public static void Run()
    {
        int rows = ReadEnvInt("SHARPCOREDB_SLOT_ROWS", 2000);
        int cycles = ReadEnvInt("SHARPCOREDB_SLOT_CYCLES", rows);
        int reps = ReadEnvInt("SHARPCOREDB_SLOT_REPS", 1);

        Console.WriteLine($"SLOT-REUSE workload: {rows} rows, {cycles} delete+insert churn cycles, {reps} rep(s)");
        Console.WriteLine("Arms: AppendOnly slot-reuse off/on (encrypted default + NoEncrypt) and PageBased (encrypted + plain), SQLite plain reference.");
        Console.WriteLine();

        var armNames = new[]
        {
            "AppendOnly-off-encrypted",
            "AppendOnly-on-encrypted",
            "AppendOnly-off-plain",
            "AppendOnly-on-plain",
            "PageBased-encrypted",
            "PageBased-plain",
            "SQLite-plain",
        };

        var results = new Dictionary<string, List<ArmResult>>(StringComparer.Ordinal);
        for (int rep = 1; rep <= reps; rep++)
        {
            foreach (string arm in armNames)
            {
                var result = RunArm(arm, rows, cycles, rep);
                if (!results.TryGetValue(arm, out var list))
                {
                    list = [];
                    results[arm] = list;
                }

                list.Add(result);
                Console.WriteLine(
                    $"rep {rep}/{reps} {arm,-26} {result.OpsPerSec,10:N0} ops/s  " +
                    $"data {result.InitialBytes,10:N0} -> {result.FinalBytes,10:N0} B (+{result.FinalBytes - result.InitialBytes:N0})");
            }
        }

        Console.WriteLine();
        var medians = new Dictionary<string, ArmResult>(StringComparer.Ordinal);
        foreach (string arm in armNames)
        {
            var list = results[arm].OrderBy(r => r.OpsPerSec).ToList();
            medians[arm] = list[list.Count / 2];
        }

        var sqlite = medians["SQLite-plain"];
        var onEnc = medians["AppendOnly-on-encrypted"];
        var offEnc = medians["AppendOnly-off-encrypted"];
        var onPlain = medians["AppendOnly-on-plain"];
        var offPlain = medians["AppendOnly-off-plain"];
        var pageEnc = medians["PageBased-encrypted"];
        var pagePlain = medians["PageBased-plain"];

        Console.WriteLine("Self-comparison (ratio > 1 means slot reuse is faster):");
        PrintRatio("AppendOnly encrypted on/off", onEnc.OpsPerSec, offEnc.OpsPerSec);
        PrintRatio("AppendOnly NoEncrypt on/off", onPlain.OpsPerSec, offPlain.OpsPerSec);
        Console.WriteLine($"  File growth encrypted off={offEnc.FinalBytes - offEnc.InitialBytes:N0} B, on={onEnc.FinalBytes - onEnc.InitialBytes:N0} B");
        Console.WriteLine($"  File growth NoEncrypt off={offPlain.FinalBytes - offPlain.InitialBytes:N0} B, on={onPlain.FinalBytes - onPlain.InitialBytes:N0} B");
        Console.WriteLine($"  PageBased vs AppendOnly encrypted: {pageEnc.OpsPerSec / offEnc.OpsPerSec:F3}x");
        Console.WriteLine($"  PageBased vs AppendOnly plain: {pagePlain.OpsPerSec / offPlain.OpsPerSec:F3}x");
        Console.WriteLine($"  AppendOnly on encrypted vs SQLite: {onEnc.OpsPerSec / sqlite.OpsPerSec:F3}x");
        Console.WriteLine($"  AppendOnly on NoEncrypt vs SQLite: {onPlain.OpsPerSec / sqlite.OpsPerSec:F3}x");

        WriteResultFile(rows, cycles, reps, medians, onEnc, offEnc, onPlain, offPlain, pageEnc, pagePlain, sqlite);
    }

    private static void PrintRatio(string label, double numerator, double denominator) =>
        Console.WriteLine($"  {label}: {numerator / denominator:F3}x ({numerator:N0} vs {denominator:N0} ops/s)");

    private static ArmResult RunArm(string arm, int rows, int cycles, int rep)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"scdb_slot_reuse_{arm}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            if (arm == "SQLite-plain")
            {
                return RunSqlite(dir, rows, cycles);
            }

            bool pageBased = arm.StartsWith("PageBased", StringComparison.Ordinal);
            bool noEncrypt = arm.EndsWith("-plain", StringComparison.Ordinal);
            bool slotReuse = arm.Contains("-on-", StringComparison.Ordinal);

            var services = new ServiceCollection();
            services.AddSharpCoreDB();
            var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
            var config = Program.BuildConfig(
                pageBased ? StorageEngineType.PageBased : StorageEngineType.AppendOnly,
                fixedWidth: false,
                noEncrypt: noEncrypt,
                atRestRecords: true,
                slotReuse: slotReuse);

            var db = (Database)factory.Create(dir, "bench123", isReadOnly: false, config: config);
            try
            {
                db.ExecuteSQL(pageBased ? PageBasedTableSql : TableSql);
                var seed = new List<string>(rows);
                for (int i = 1; i <= rows; i++)
                {
                    seed.Add($"INSERT INTO items (id, val) VALUES ({i}, 'value-{i:D7}')");
                }

                db.ExecuteBatchSQL(seed);
                db.Flush();
                long initialBytes = DataBytes(dir, pageBased);

                var sw = Stopwatch.StartNew();
                for (int i = 0; i < cycles; i++)
                {
                    int deleteId = i < rows ? 1 + i : rows + 1 + (i - rows);
                    int insertId = rows + 1 + i;
                    db.ExecuteSQL($"DELETE FROM items WHERE id = {deleteId}");
                    db.ExecuteSQL($"INSERT INTO items (id, val) VALUES ({insertId}, 'value-{insertId:D7}')");
                }

                db.Flush();
                sw.Stop();
                long finalBytes = DataBytes(dir, pageBased);
                long rowCount = Convert.ToInt64(
                    db.ExecuteQuery("SELECT COUNT(*) FROM items")[0].Values.First(),
                    CultureInfo.InvariantCulture);
                double opsPerSec = (cycles * 2.0) / Math.Max(sw.Elapsed.TotalSeconds, 0.0001);
                return new ArmResult($"{arm}-r{rep}", opsPerSec, initialBytes, finalBytes, rowCount);
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    private static ArmResult RunSqlite(string dir, int rows, int cycles)
    {
        SQLitePCL.Batteries_V2.Init();
        string path = Path.Combine(dir, "items.db");
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            pragma.ExecuteNonQuery();
        }

        using (var create = conn.CreateCommand())
        {
            create.CommandText = TableSql;
            create.ExecuteNonQuery();
        }

        using (var tx = conn.BeginTransaction())
        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO items (id, val) VALUES ($id, $val)";
            var pId = insert.CreateParameter();
            var pVal = insert.CreateParameter();
            pId.ParameterName = "$id";
            pVal.ParameterName = "$val";
            insert.Parameters.Add(pId);
            insert.Parameters.Add(pVal);
            for (int i = 1; i <= rows; i++)
            {
                pId.Value = i;
                pVal.Value = $"value-{i:D7}";
                insert.ExecuteNonQuery();
            }

            tx.Commit();
        }

        long initialBytes = Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);
        using var delete = conn.CreateCommand();
        delete.CommandText = "DELETE FROM items WHERE id = $id";
        var dId = delete.CreateParameter();
        dId.ParameterName = "$id";
        delete.Parameters.Add(dId);
        using var ins = conn.CreateCommand();
        ins.CommandText = "INSERT INTO items (id, val) VALUES ($id, $val)";
        var iId = ins.CreateParameter();
        var iVal = ins.CreateParameter();
        iId.ParameterName = "$id";
        iVal.ParameterName = "$val";
        ins.Parameters.Add(iId);
        ins.Parameters.Add(iVal);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < cycles; i++)
        {
            int deleteId = i < rows ? 1 + i : rows + 1 + (i - rows);
            int insertId = rows + 1 + i;
            dId.Value = deleteId;
            delete.ExecuteNonQuery();
            iId.Value = insertId;
            iVal.Value = $"value-{insertId:D7}";
            ins.ExecuteNonQuery();
        }

        sw.Stop();
        using (var checkpoint = conn.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }

        long finalBytes = Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length);
        double opsPerSec = (cycles * 2.0) / Math.Max(sw.Elapsed.TotalSeconds, 0.0001);
        return new ArmResult("SQLite-plain", opsPerSec, initialBytes, finalBytes, rows);
    }

    private static long DataBytes(string dir, bool pageBased)
    {
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(dir))
        {
            string name = Path.GetFileName(file);
            if (pageBased
                    ? name.EndsWith(".pages", StringComparison.OrdinalIgnoreCase)
                    : name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ovf", StringComparison.OrdinalIgnoreCase))
            {
                total += new FileInfo(file).Length;
            }
        }

        return total;
    }

    private static void WriteResultFile(
        int rows,
        int cycles,
        int reps,
        Dictionary<string, ArmResult> medians,
        ArmResult onEnc,
        ArmResult offEnc,
        ArmResult onPlain,
        ArmResult offPlain,
        ArmResult pageEnc,
        ArmResult pagePlain,
        ArmResult sqlite)
    {
        string projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        string resultsDir = Path.Combine(projectDir, "results");
        Directory.CreateDirectory(resultsDir);
        string path = Path.Combine(resultsDir, $"slot_reuse_{DateTime.Now:yyyyMMdd_HHmmss}.json");

        var payload = new Dictionary<string, object>
        {
            ["Workload"] = new Dictionary<string, object>
            {
                ["Rows"] = rows,
                ["Cycles"] = cycles,
                ["Reps"] = reps,
                ["StatementsPerCycle"] = 2,
                ["Mode"] = "Delete + equal-size INSERT from equal-size seed; auto-commit per statement",
            },
            ["Medians"] = medians.ToDictionary(
                kv => kv.Key,
                kv => new Dictionary<string, object>
                {
                    ["OpsPerSec"] = kv.Value.OpsPerSec,
                    ["InitialBytes"] = kv.Value.InitialBytes,
                    ["FinalBytes"] = kv.Value.FinalBytes,
                    ["GrowthBytes"] = kv.Value.FinalBytes - kv.Value.InitialBytes,
                    ["Rows"] = kv.Value.Rows,
                }),
            ["Ratios"] = new Dictionary<string, object>
            {
                ["AppendOnlyOnOverOffEncrypted"] = onEnc.OpsPerSec / offEnc.OpsPerSec,
                ["AppendOnlyOnOverOffPlain"] = onPlain.OpsPerSec / offPlain.OpsPerSec,
                ["PageBasedOverAppendOnlyEncrypted"] = pageEnc.OpsPerSec / offEnc.OpsPerSec,
                ["PageBasedOverAppendOnlyPlain"] = pagePlain.OpsPerSec / offPlain.OpsPerSec,
                ["AppendOnlyOnEncryptedOverSqlite"] = onEnc.OpsPerSec / sqlite.OpsPerSec,
                ["AppendOnlyOnPlainOverSqlite"] = onPlain.OpsPerSec / sqlite.OpsPerSec,
            },
            ["Environment"] = new Dictionary<string, object>
            {
                ["OS"] = Environment.OSVersion.ToString(),
                ["Runtime"] = Environment.Version.ToString(),
                ["Architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                ["TimestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            },
        };

        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Results saved to: {path}");
    }

    private static int ReadEnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
}
