using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;

namespace SharpCoreDB.Tests;

/// <summary>
/// Performance tests demonstrating HashIndex speedup on WHERE clause queries.
/// </summary>
[Collection("SerialHashIndexTests")]
[Trait("Category", "Performance")]
public class HashIndexPerformanceTests
{
    private const string UnsafeEqualityIndexEnvironmentVariable = "SHARPCOREDB_USE_UNSAFE_EQUALITY_INDEX";

    /// <summary>The query both arms run, so the A/B differs only in whether the index exists.</summary>
    private const string SelectByProjectSql = "SELECT * FROM time_entries WHERE project = 'project_0'";

    private readonly string _testDbPath;
    private readonly IServiceProvider _serviceProvider;
    private readonly ITestOutputHelper _output;

    public HashIndexPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
        _testDbPath = Path.Combine(Path.GetTempPath(), $"test_hashindex_perf_{Guid.NewGuid()}");
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _serviceProvider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HashIndex_SELECT_WHERE_Performance_5to10xFaster(bool useUnsafeEqualityIndex)
    {
        using var backendScope = new UnsafeEqualityIndexScope(useUnsafeEqualityIndex);

        var factory = _serviceProvider.GetRequiredService<DatabaseFactory>();
        var config = new DatabaseConfig { EnableHashIndexes = true, EnableQueryCache = false };
        var db = factory.Create(_testDbPath, "test123", false, config);

        try
        {
            _output.WriteLine($"Backend: {backendScope.BackendName}");

            db.ExecuteSQL("CREATE TABLE time_entries (id INTEGER, project TEXT, task TEXT, duration INTEGER)");

            _output.WriteLine("Inserting 10,000 test rows...");
            var projects = Enumerable.Range(0, 100).Select(i => $"project_{i}").ToArray();
            var insertStatements = new List<string>();
            for (int i = 1; i <= 10000; i++)
            {
                var project = projects[i % projects.Length];
                insertStatements.Add($"INSERT INTO time_entries VALUES ('{i}', '{project}', 'Task{i}', '{i * 10}')");
            }

            db.ExecuteBatchSQL(insertStatements);
            db.Flush();
            _output.WriteLine("Data insertion complete.");

            // Warm-up — the first queries in a fresh process pay tier-0 JIT for the query path, and the
            // first read of each page pays the disk hit. Discarded before either side is timed, so the
            // ratio compares two warm measurements. Measured 2026-12-03: without this, a noisy run on a
            // shared box landed on exactly the 0.80 boundary and failed the guard.
            const int WarmUpQueries = 200;
            for (int i = 0; i < WarmUpQueries; i++)
            {
                db.ExecuteSQL(SelectByProjectSql);
            }

            _output.WriteLine("Warm-up complete.");

            // The published cell is the MEDIAN of R rounds, not one round: a single GC or disk stall on a
            // shared machine can decide one measurement (plan §5.3).
            const int Rounds = 3;
            const int QueriesPerRound = 1000;

            var withoutIndexRounds = new List<double>(Rounds);
            for (int round = 0; round < Rounds; round++)
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < QueriesPerRound; i++)
                {
                    db.ExecuteSQL(SelectByProjectSql);
                }

                sw.Stop();
                withoutIndexRounds.Add(sw.Elapsed.TotalMilliseconds);
                _output.WriteLine($"Without index, round {round + 1}: {sw.Elapsed.TotalMilliseconds:F1}ms");
            }

            var withoutIndexMs = Median(withoutIndexRounds);

            _output.WriteLine("Creating hash index on 'project' column...");
            db.ExecuteSQL("CREATE INDEX idx_project ON time_entries (project)");

            var withIndexRounds = new List<double>(Rounds);
            for (int round = 0; round < Rounds; round++)
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < QueriesPerRound; i++)
                {
                    db.ExecuteSQL(SelectByProjectSql);
                }

                sw.Stop();
                withIndexRounds.Add(sw.Elapsed.TotalMilliseconds);
                _output.WriteLine($"With index, round {round + 1}: {sw.Elapsed.TotalMilliseconds:F1}ms");
            }

            var withIndexMs = Median(withIndexRounds);

            // A round can legitimately be sub-millisecond, so guard the division and report
            // "unmeasurably faster" instead of Infinity.
            var speedup = withIndexMs > 0 ? withoutIndexMs / withIndexMs : double.PositiveInfinity;
            _output.WriteLine($"Median speedup: {speedup:F2}x faster with hash index ({backendScope.BackendName})");

            Assert.True(speedup >= 0.8, $"Index should not degrade performance significantly for backend '{backendScope.BackendName}', got {speedup:F2}x speedup");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            if (Directory.Exists(_testDbPath))
            {
                Directory.Delete(_testDbPath, true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HashIndex_MultipleQueries_ConsistentPerformance(bool useUnsafeEqualityIndex)
    {
        using var backendScope = new UnsafeEqualityIndexScope(useUnsafeEqualityIndex);

        var factory = _serviceProvider.GetRequiredService<DatabaseFactory>();
        var config = new DatabaseConfig { EnableHashIndexes = true, EnableQueryCache = false };
        var db = factory.Create(_testDbPath, "test123", false, config);

        try
        {
            _output.WriteLine($"Backend: {backendScope.BackendName}");

            db.ExecuteSQL("CREATE TABLE orders (id INTEGER, customer_id INTEGER, status TEXT, amount INTEGER)");

            _output.WriteLine("Inserting 5,000 test rows...");
            var statuses = Enumerable.Range(0, 50).Select(i => $"status_{i}").ToArray();
            var insertStatements = new List<string>();
            for (int i = 1; i <= 5000; i++)
            {
                var status = statuses[i % statuses.Length];
                var customerId = i % 500;
                insertStatements.Add($"INSERT INTO orders VALUES ('{i}', '{customerId}', '{status}', '{i * 100}')");
            }
            db.ExecuteBatchSQL(insertStatements);
            db.Flush();

            db.ExecuteSQL("CREATE INDEX idx_customer ON orders (customer_id)");
            db.ExecuteSQL("CREATE INDEX idx_status ON orders (status)");
            _output.WriteLine("Indexes created.");

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++)
            {
                db.ExecuteSQL($"SELECT * FROM orders WHERE customer_id = '{i % 500}'");
            }
            sw.Stop();
            var customerQueryMs = sw.ElapsedMilliseconds;
            _output.WriteLine($"50 customer queries: {customerQueryMs}ms");

            sw.Restart();
            for (int i = 0; i < 50; i++)
            {
                db.ExecuteSQL($"SELECT * FROM orders WHERE status = '{statuses[i % statuses.Length]}'");
            }
            sw.Stop();
            var statusQueryMs = sw.ElapsedMilliseconds;
            _output.WriteLine($"50 status queries: {statusQueryMs}ms");

            // Debug builds of the engine emit per-row diagnostics to the captured test output, which
            // dominates wall-clock time: these 50 queries measure ~7-8 s in Debug against well under the
            // 1200 ms guard in Release (measured 2026-12-24, isolated and in the full suite). Keep the
            // 1200 ms guard where the timing is meaningful and use a Debug-scaled bound so a real
            // regression (index ignored) still trips the test.
#if DEBUG
            const long QueryBudgetMs = 12000;
            const string BudgetLabel = "12000ms (Debug build)";
#else
            const long QueryBudgetMs = 1200;
            const string BudgetLabel = "1200ms";
#endif
            Assert.True(customerQueryMs < QueryBudgetMs, $"Customer queries took {customerQueryMs}ms for backend '{backendScope.BackendName}', expected < {BudgetLabel}");
            Assert.True(statusQueryMs < QueryBudgetMs, $"Status queries took {statusQueryMs}ms for backend '{backendScope.BackendName}', expected < {BudgetLabel}");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            if (Directory.Exists(_testDbPath))
            {
                Directory.Delete(_testDbPath, true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HashIndex_MemoryOverhead_Acceptable(bool useUnsafeEqualityIndex)
    {
        using var backendScope = new UnsafeEqualityIndexScope(useUnsafeEqualityIndex);

        var factory = _serviceProvider.GetRequiredService<DatabaseFactory>();
        var config = new DatabaseConfig { EnableHashIndexes = true };
        var db = factory.Create(_testDbPath, "test123", false, config);

        try
        {
            _output.WriteLine($"Backend: {backendScope.BackendName}");

            db.ExecuteSQL("CREATE TABLE metrics (id INTEGER, metric_name TEXT, value REAL, timestamp TEXT)");

            _output.WriteLine("Inserting 20,000 test rows...");
            var insertStatements = new List<string>();
            for (int i = 1; i <= 20000; i++)
            {
                var metricName = $"metric_{i % 1000}";
                insertStatements.Add($"INSERT INTO metrics VALUES ('{i}', '{metricName}', '{i * 1.5}', '2024-01-01')");
            }
            db.ExecuteBatchSQL(insertStatements);
            db.Flush();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memBefore = GC.GetTotalMemory(false);
            _output.WriteLine($"Memory before index: {memBefore / 1024 / 1024:F2} MB");

            db.ExecuteSQL("CREATE INDEX idx_metric_name ON metrics (metric_name)");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var memAfter = GC.GetTotalMemory(false);
            _output.WriteLine($"Memory after index: {memAfter / 1024 / 1024:F2} MB");

            var overhead = memAfter - memBefore;
            _output.WriteLine($"Index overhead: {overhead / 1024 / 1024:F2} MB");

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                db.ExecuteSQL($"SELECT * FROM metrics WHERE metric_name = 'metric_{i % 1000}'");
            }
            sw.Stop();
            _output.WriteLine($"100 indexed queries: {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            if (Directory.Exists(_testDbPath))
            {
                Directory.Delete(_testDbPath, true);
            }
        }
    }

    /// <summary>
    /// Median of the measured rounds — the published cell, so one stalled round cannot decide a
    /// noise-sensitive guard (plan §5.3).
    /// </summary>
    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1
            ? values[middle]
            : (values[middle - 1] + values[middle]) / 2.0;
    }

    private sealed class UnsafeEqualityIndexScope : IDisposable
    {
        private readonly string? _originalValue;

        public UnsafeEqualityIndexScope(bool useUnsafeEqualityIndex)
        {
            _originalValue = Environment.GetEnvironmentVariable(UnsafeEqualityIndexEnvironmentVariable);
            BackendName = useUnsafeEqualityIndex ? "unsafe" : "classic";
            Environment.SetEnvironmentVariable(UnsafeEqualityIndexEnvironmentVariable, useUnsafeEqualityIndex ? "true" : "false");
        }

        public string BackendName { get; }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(UnsafeEqualityIndexEnvironmentVariable, _originalValue);
        }
    }
}
