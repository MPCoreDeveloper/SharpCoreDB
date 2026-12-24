// <copyright file="Program.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using System.Diagnostics;

namespace SharpCoreDB.Benchmarks.EncryptedSqlite;

// Encrypted-at-rest benchmark: SharpCoreDB (AES-256-GCM by default) vs SQLite plain and SQLite3
// Multiple Ciphers (sqlite3mc, MIT). sqlite3mc is the open-source replacement for the deprecated
// SQLitePCLRaw.bundle_e_sqlcipher and exposes ChaCha20-Poly1305, AES-256-GCM and SQLCipher-compat
// from one native library. Ciphers differ: SQLCipher-compat is AES-256-CBC + HMAC (two passes);
// ChaCha20-Poly1305 and AES-256-GCM are single-pass AEADs. AES-256-GCM is the closest match to
// SharpCoreDB. Rates are single-sample micro-benchmarks (warm-up + one timed pass), quoted as
// rates, never absolutes.

internal static class Program
{
    private const string Password = "bench123"; // NOSONAR:S2068 - throwaway local benchmark credential
    private const int RowCount = 20_000;
    private const int LookupCount = 5_000;

    private const string CreateTableSql = @"CREATE TABLE bench_records (
        id INTEGER PRIMARY KEY,
        name TEXT,
        email TEXT,
        age INTEGER,
        salary DECIMAL,
        created DATETIME
    )";

    private static void Main()
    {
        Console.WriteLine("Encrypted-at-rest benchmark: SharpCoreDB vs SQLite (plain + SQLite3 Multiple Ciphers)");
        Console.WriteLine("Ciphers: ChaCha20-Poly1305 (default), AES-256-GCM (aes256gcm), SQLCipher AES-256-CBC (sqlcipher)");
        Console.WriteLine();

        SQLitePCL.Batteries_V2.Init();

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();

        WarmupJit(factory);

        const int Rounds = 5;
        var arms = new (string Label, Func<ArmResult> Run)[]
        {
            ("SharpCoreDB  AES-256-GCM", () => RunSharpCore(factory, "SharpCoreDB  AES-256-GCM", encrypt: true)),
            ("SharpCoreDB  plain", () => RunSharpCore(factory, "SharpCoreDB  plain", encrypt: false)),
            ("SQLite  plain", () => RunSqlite("SQLite  plain", path => $"Data Source={path}")),
            ("SQLite 3MC  ChaCha20-Poly1305", () => RunSqlite("SQLite 3MC  ChaCha20-Poly1305", path => Sqlite3Mc(path))),
            ("SQLite 3MC  AES-256-GCM", () => RunSqlite("SQLite 3MC  AES-256-GCM", path => Sqlite3Mc($"file:{Forward(path)}?cipher=aes256gcm"))),
            ("SQLite 3MC  SQLCipher (CBC)", () => RunSqlite("SQLite 3MC  SQLCipher (CBC)", path => Sqlite3Mc($"file:{Forward(path)}?cipher=sqlcipher&legacy=4"))),
        };

        var samples = arms.ToDictionary(
            a => a.Label,
            _ => (Ins: new List<double>(), Read: new List<double>(), Upd: new List<double>()));

        for (int round = 0; round < Rounds; round++)
        {
            Console.WriteLine($"Round {round + 1}/{Rounds}...");
            foreach (var arm in arms)
            {
                var r = arm.Run();
                samples[arm.Label].Ins.Add(r.InsertPerSec);
                samples[arm.Label].Read.Add(r.ReadPerSec);
                samples[arm.Label].Upd.Add(r.UpdatePerSec);
            }
        }

        PrintTable(samples, Rounds);
    }

    // JIT warm-up: exercise every engine/cipher path once on a tiny dataset so the measured arms
    // below do not absorb first-run JIT compilation, which would bias the first arm in each group.
    private static void WarmupJit(DatabaseFactory factory)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"scdb_warm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var encrypt in new[] { false, true })
            {
                var cfg = new DatabaseConfig
                {
                    NoEncryptMode = !encrypt,
                    StorageEngineType = StorageEngineType.PageBased,
                    SqlValidationMode = SharpCoreDB.Services.SqlQueryValidator.ValidationMode.Disabled,
                    StrictParameterValidation = false,
                };
                var db = (Database)factory.Create(dir + (encrypt ? "_e" : "_p"), Password, false, cfg);
                db.ExecuteSQL(CreateTableSql);
                db.ExecuteBatchSQL(BuildInserts(0, 20));
                _ = db.ExecuteQuery("SELECT * FROM bench_records WHERE id = 0").Count;
                db.ExecuteBatchSQL(BuildUpdates(20));
                db.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ }
        }

        // One fresh file per cipher: SQLite connection pooling can keep the previous file open, so
        // reusing a single path would reopen a stale plaintext DB with a key and fail ("not a database").
        string[] ciphers = ["plain", "chacha20", "aes256gcm", "sqlcipher"];
        foreach (var cipher in ciphers)
        {
            var file = Path.Combine(Path.GetTempPath(), $"sqlite_warm_{Guid.NewGuid():N}.db");
            var cs = cipher switch
            {
                "chacha20" => Sqlite3Mc(file),
                "aes256gcm" => Sqlite3Mc($"file:{Forward(file)}?cipher=aes256gcm"),
                "sqlcipher" => Sqlite3Mc($"file:{Forward(file)}?cipher=sqlcipher&legacy=4"),
                _ => $"Data Source={file}",
            };

            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = CreateTableSql;
                cmd.ExecuteNonQuery();
                BulkInsertSqlite(conn, 0, 20);
                PointReadSqlite(conn, 20);
                BulkUpdateSqlite(conn, 20);
            }

            try { File.Delete(file); } catch { /* best-effort cleanup */ }
        }
    }

    private static ArmResult RunSharpCore(DatabaseFactory factory, string label, bool encrypt)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"scdb_encbench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var config = new DatabaseConfig
        {
            NoEncryptMode = !encrypt,
            StorageEngineType = StorageEngineType.PageBased,
            EnablePageCache = true,
            PageCacheCapacity = 20000,
            UseMemoryMapping = true,
            SqlValidationMode = SharpCoreDB.Services.SqlQueryValidator.ValidationMode.Disabled,
            StrictParameterValidation = false,
        };

        var db = (Database)factory.Create(dir, Password, false, config);
        try
        {
            db.ExecuteSQL(CreateTableSql);

            db.ExecuteBatchSQL(BuildInserts(0, 500));
            var insertPerSec = MeasureOnce(RowCount, () => db.ExecuteBatchSQL(BuildInserts(500, RowCount)));
            db.ForceSave();

            var readPerSec = Measure(LookupCount, () =>
            {
                for (int i = 0; i < LookupCount; i++)
                {
                    int id = i % RowCount;
                    var rows = db.ExecuteQuery($"SELECT * FROM bench_records WHERE id = {id}"); // NOSONAR:S2077
                    _ = rows.Count;
                }
            });

            var updatePerSec = Measure(LookupCount, () => db.ExecuteBatchSQL(BuildUpdates(LookupCount)));

            return new ArmResult(label, encrypt, insertPerSec, readPerSec, updatePerSec);
        }
        finally
        {
            db.Dispose();
            try { Directory.Delete(dir, true); } catch { /* best-effort cleanup */ }
        }
    }

    private static ArmResult RunSqlite(string label, Func<string, string> connectionString)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"sqlite_encbench_{Guid.NewGuid():N}.db");
        try
        {
            using var conn = new SqliteConnection(connectionString(dbFile));
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = CreateTableSql;
                cmd.ExecuteNonQuery();
            }

            BulkInsertSqlite(conn, 0, 500);
            var insertPerSec = MeasureOnce(RowCount, () => BulkInsertSqlite(conn, 500, RowCount));

            var readPerSec = Measure(LookupCount, () => PointReadSqlite(conn, LookupCount));

            var updatePerSec = Measure(LookupCount, () => BulkUpdateSqlite(conn, LookupCount));

            return new ArmResult(label, Encrypted: false, insertPerSec, readPerSec, updatePerSec);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { /* best-effort cleanup */ }
        }
    }

    private static List<string> BuildInserts(int startId, int count)
    {
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int id = startId + i;
            list.Add($"INSERT INTO bench_records (id, name, email, age, salary, created) VALUES ({id}, 'User{id}', 'user{id}@test.com', {20 + (id % 50)}, {30000 + (id % 70000)}, '2025-01-01')"); // NOSONAR:S2077
        }

        return list;
    }

    private static List<string> BuildUpdates(int count)
    {
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            int id = i % RowCount;
            list.Add($"UPDATE bench_records SET salary = {50000 + id} WHERE id = {id}"); // NOSONAR:S2077
        }

        return list;
    }

    private static void BulkInsertSqlite(SqliteConnection conn, int startId, int count)
    {
        using var txn = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = txn;
        cmd.CommandText = "INSERT INTO bench_records (id, name, email, age, salary, created) VALUES (@id, @name, @email, @age, @salary, @created)";

        var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);
        var nameParam = cmd.Parameters.Add("@name", SqliteType.Text);
        var emailParam = cmd.Parameters.Add("@email", SqliteType.Text);
        var ageParam = cmd.Parameters.Add("@age", SqliteType.Integer);
        var salaryParam = cmd.Parameters.Add("@salary", SqliteType.Real);
        var createdParam = cmd.Parameters.Add("@created", SqliteType.Text);

        for (int i = 0; i < count; i++)
        {
            int id = startId + i;
            idParam.Value = id;
            nameParam.Value = $"User{id}";
            emailParam.Value = $"user{id}@test.com";
            ageParam.Value = 20 + (id % 50);
            salaryParam.Value = 30000 + (id % 70000);
            createdParam.Value = "2025-01-01";
            cmd.ExecuteNonQuery();
        }

        txn.Commit();
    }

    private static void PointReadSqlite(SqliteConnection conn, int count)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM bench_records WHERE id = @id";
        var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);

        for (int i = 0; i < count; i++)
        {
            idParam.Value = i % RowCount;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) { /* materialize the single row */ }
        }
    }

    private static void BulkUpdateSqlite(SqliteConnection conn, int count)
    {
        using var txn = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = txn;
        cmd.CommandText = "UPDATE bench_records SET salary = @salary WHERE id = @id";

        var salaryParam = cmd.Parameters.Add("@salary", SqliteType.Real);
        var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);

        for (int i = 0; i < count; i++)
        {
            int id = i % RowCount;
            idParam.Value = id;
            salaryParam.Value = 50000 + id;
            cmd.ExecuteNonQuery();
        }

        txn.Commit();
    }

    private static double MeasureOnce(int count, Action body)
    {
        var sw = Stopwatch.StartNew();
        body();
        sw.Stop();
        return sw.Elapsed.TotalSeconds > 0 ? count / sw.Elapsed.TotalSeconds : 0;
    }

    private static double Measure(int count, Action body)
    {
        body(); // warm-up
        var sw = Stopwatch.StartNew();
        body();
        sw.Stop();
        return sw.Elapsed.TotalSeconds > 0 ? count / sw.Elapsed.TotalSeconds : 0;
    }

    private static string Forward(string path) => path.Replace('\\', '/');

    /// <summary>
    /// Builds an SQLite3 Multiple Ciphers connection string for <paramref name="dataSource"/> through the connection
    /// string builder, so the throwaway benchmark credential is set through the typed <c>Password</c> property
    /// instead of being spelled into an interpolated connection string.
    /// </summary>
    /// <param name="dataSource">The data source (file path, or a <c>file:</c> URI with cipher parameters).</param>
    /// <returns>The connection string.</returns>
    private static string Sqlite3Mc(string dataSource) =>
        new SqliteConnectionStringBuilder { DataSource = dataSource, Password = Password }.ToString();

    private static void PrintTable(Dictionary<string, (List<double> Ins, List<double> Read, List<double> Upd)> samples, int rounds)
    {
        Console.WriteLine();
        Console.WriteLine($"Median of {rounds} rounds - {RowCount:N0} rows, {LookupCount:N0} lookups/updates per op");
        Console.WriteLine($"{"Engine / cipher",-34} {"Insert/s",12} {"Read/s",12} {"Update/s",12}");
        Console.WriteLine(new string('-', 72));

        var bestIns = samples.Values.Max(s => Median(s.Ins));
        var bestRead = samples.Values.Max(s => Median(s.Read));
        var bestUpd = samples.Values.Max(s => Median(s.Upd));

        foreach (var kv in samples)
        {
            var ins = Median(kv.Value.Ins);
            var read = Median(kv.Value.Read);
            var upd = Median(kv.Value.Upd);
            // Exact equality is intended here (both values come from the same sampled list), but an epsilon states the
            // intent and satisfies the floating-point comparison rule: rates are in the thousands, so 1e-6 is exact.
            const double SameRate = 1e-6;
            var markIns = Math.Abs(ins - bestIns) <= SameRate ? " *" : "";
            var markRead = Math.Abs(read - bestRead) <= SameRate ? " *" : "";
            var markUpd = Math.Abs(upd - bestUpd) <= SameRate ? " *" : "";
            Console.WriteLine($"{kv.Key,-34} {ins,12:N0}{markIns} {read,12:N0}{markRead} {upd,12:N0}{markUpd}");
        }

        Console.WriteLine(new string('-', 72));
        Console.WriteLine("* = fastest in that column");
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        int n = sorted.Length;
        if (n == 0)
        {
            return 0;
        }

        return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0;
    }

    private sealed record ArmResult(string Label, bool Encrypted, double InsertPerSec, double ReadPerSec, double UpdatePerSec);
}
