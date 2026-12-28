// <copyright file="VectorQueryRowFetchMeasurement.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Hybrid;

/// <summary>
/// Issue #962 (spec 016 E3, task T021) — the measurement behind SC-003: at 100 000 rows a top-10 vector query
/// materialises k rows instead of the table, with the encrypted and <c>NoEncryptMode=true</c> arms side by side.
/// <para>
/// <b>This class does nothing unless <c>SCDB_VECTOR_ROW_FETCH_MEASURE=1</c> is set</b>, so the normal suite stays fast: a
/// run seeds two 100 000-row databases, builds a vector index over each and times a few hundred queries. It writes the
/// numbers to the file named by <c>SCDB_VECTOR_ROW_FETCH_MEASURE_OUT</c> and to standard output, and the notes in
/// <c>docs/Vectors/PERFORMANCE_NOTES.md</c> quote that file.
/// </para>
/// <para>
/// <b>Counting.</b> Two decorators, both the repository's own harness pattern, count while the real implementation stays
/// untouched: <see cref="CountingTable"/> wraps the database's <see cref="ITable"/> and counts the <i>rows</i> every
/// <c>Select</c>, <c>SelectIncludingRowId</c> and <c>FindByPrimaryKey</c> returns — the same two calls
/// <c>FakeVectorTable</c> in <c>VectorQueryRowFetchTests</c> counts as <c>TableReads</c> and <c>KeyLookups</c>, here
/// counted in rows; and <see cref="CountingVectorOptimizer"/> wraps the registered optimizer so a SQL query that
/// silently fell back to the scan would show up as a declined optimization (the decorator
/// <c>tests/SharpCoreDB.Tests/Vector/VectorIndexPersistenceTests.cs</c> uses).
/// </para>
/// </summary>
public sealed class VectorQueryRowFetchMeasurement : IDisposable
{
    private const string EnableVariable = "SCDB_VECTOR_ROW_FETCH_MEASURE";
    private const string OutputVariable = "SCDB_VECTOR_ROW_FETCH_MEASURE_OUT";
    private const string RowsVariable = "SCDB_VECTOR_ROW_FETCH_MEASURE_ROWS";

    private const int DefaultRows = 100_000;
    private const int Dimensions = 128;
    private const int K = 10;
    private const int InsertBatchSize = 1_000;
    private const int WarmupQueries = 20;
    private const int MeasuredQueries = 200;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VectorMeasure_{Guid.NewGuid():N}");
    private readonly VectorOptimizerActivity _activity = new();
    private readonly ServiceProvider _provider;

    /// <summary>Registers the engine and wraps its optimizer in the counting decorator.</summary>
    public VectorQueryRowFetchMeasurement()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new CountingVectorOptimizer(real, this._activity));

        _provider = services.BuildServiceProvider();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _provider.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory holding two 100 000-row databases.
        }
        catch (UnauthorizedAccessException)
        {
            // Same: the numbers are already written, a leaked temp directory must not fail the run.
        }
    }

    /// <summary>
    /// Runs the SC-003 measurement when <c>SCDB_VECTOR_ROW_FETCH_MEASURE=1</c> is set: a top-10 cosine query at
    /// 100 000 rows, encrypted and <c>NoEncryptMode=true</c>, with the rows materialised per query counted and the
    /// latency (median ms, qps) recorded per arm.
    /// </summary>
    [Fact]
    public void Measure_Top10VectorQuery_At100kRows_EncryptedAndNoEncryptModeSideBySide()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) is not ("1" or "true" or "TRUE"))
        {
            return;
        }

        var rows = ReadRowCount();
        var queries = CreateQueries(WarmupQueries + MeasuredQueries);
        Directory.CreateDirectory(_root);

        var arms = new List<ArmResult>
        {
            this.MeasureArm("encrypted (default)", noEncrypt: false, rows, queries),
            this.MeasureArm("NoEncryptMode=true", noEncrypt: true, rows, queries),
        };

        var report = BuildReport(rows, arms);
        var outputPath = Environment.GetEnvironmentVariable(OutputVariable);
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            File.WriteAllText(outputPath, report);
        }

        Console.WriteLine(report);

        // SC-003, pinned on the counted numbers: k rows per query, never the table, in both arms.
        foreach (var arm in arms)
        {
            Assert.Equal(0, arm.WholeTableReads);
            Assert.Equal(0L, arm.RowsFromWholeTableReads);
            Assert.Equal(K, arm.PointLookups);
            Assert.Equal(K, arm.RowsFromPointLookups);
            Assert.Equal(K, arm.SqlRowsReturned);
            Assert.Equal(MeasuredQueries, arm.SqlOptimizedQueries);
            Assert.Equal(0, arm.SqlDeclinedQueries);
        }
    }

    /// <summary>Seeds one 100 000-row database and measures the query path of one encryption arm.</summary>
    /// <param name="arm">The arm's name, for the report.</param>
    /// <param name="noEncrypt">Whether the arm runs with <c>NoEncryptMode=true</c>.</param>
    /// <param name="rows">How many rows to seed.</param>
    /// <param name="queries">The query vectors, the same ones for every arm.</param>
    /// <returns>Everything the report prints for this arm.</returns>
    private ArmResult MeasureArm(string arm, bool noEncrypt, int rows, float[][] queries)
    {
        // Product defaults, with one change: the query cache is off. A cached answer would time a dictionary lookup
        // instead of a query (EnableQueryCache defaults to true) and neither arm would be measuring the engine.
        var config = new DatabaseConfig { NoEncryptMode = noEncrypt, EnableQueryCache = false };
        var path = Path.Combine(_root, noEncrypt ? "plaintext" : "encrypted");
        var database = _provider.GetRequiredService<DatabaseFactory>()
            .Create(path, "pw", isReadOnly: false, config: config);

        try
        {
            database.ExecuteSQL($"CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT, embedding VECTOR({Dimensions}))");
            Assert.True(database.TryGetTable("docs", out var table));

            var insertMs = Seed(table, rows);

            // ── Arm A: the optimizer over the counting table — rows materialised per query, timed ──
            var counting = new CountingTable(table);
            long buildMs;
            CountedRows materialised;
            double optimizerMedianMs;
            double optimizerQps;
            double indexOnlyMedianMs;
            double indexOnlyQps;

            using (var manager = new VectorIndexManager(new VectorSearchOptions()))
            {
                var optimizer = new VectorQueryOptimizer(manager);
                var watch = Stopwatch.StartNew();
                optimizer.BuildIndex(counting, "docs", "embedding", "FLAT");
                buildMs = watch.ElapsedMilliseconds;

                for (var i = 0; i < WarmupQueries; i++)
                {
                    Assert.NotNull(optimizer.ExecuteOptimized(
                        counting, "docs", "embedding", "VEC_DISTANCE_COSINE", queries[i], K, noEncrypt: false));
                }

                // One counted query: exactly the table reads a single top-10 query issues.
                counting.Reset();
                var one = optimizer.ExecuteOptimized(
                    counting, "docs", "embedding", "VEC_DISTANCE_COSINE", queries[0], K, noEncrypt: false);
                Assert.NotNull(one);
                Assert.Equal(K, one!.Count);
                materialised = counting.Snapshot();

                // The timed loop stays counted, so the rows-per-query figure is the measured one, not a sample.
                counting.Reset();
                var times = new double[MeasuredQueries];
                for (var i = 0; i < MeasuredQueries; i++)
                {
                    var query = queries[WarmupQueries + i];
                    watch.Restart();
                    var results = optimizer.ExecuteOptimized(
                        counting, "docs", "embedding", "VEC_DISTANCE_COSINE", query, K, noEncrypt: false);
                    watch.Stop();
                    Assert.NotNull(results);
                    Assert.Equal(K, results!.Count);
                    times[i] = watch.Elapsed.TotalMilliseconds;
                }

                var loop = counting.Snapshot();
                Assert.Equal(materialised.RowsFromPointLookups * MeasuredQueries, loop.RowsFromPointLookups);
                Assert.Equal(0L, loop.RowsFromWholeTableReads);
                (optimizerMedianMs, optimizerQps) = Summarise(times);

                // What share of that is the index itself: the same top-k search, with no row fetch behind it.
                var index = manager.GetIndex("docs", "embedding");
                Assert.NotNull(index);
                for (var i = 0; i < WarmupQueries; i++)
                {
                    Assert.Equal(K, index!.Search(queries[i], K).Count);
                }

                var indexTimes = new double[MeasuredQueries];
                for (var i = 0; i < MeasuredQueries; i++)
                {
                    watch.Restart();
                    var hits = index!.Search(queries[WarmupQueries + i], K);
                    watch.Stop();
                    Assert.Equal(K, hits.Count);
                    indexTimes[i] = watch.Elapsed.TotalMilliseconds;
                }

                (indexOnlyMedianMs, indexOnlyQps) = Summarise(indexTimes);
            }

            // ── Context: the read the pre-#962 optimizer issued per query (the whole table, as dictionaries) ──
            var selectWatch = Stopwatch.StartNew();
            var all = table.Select(null, null, true, noEncrypt);
            selectWatch.Stop();
            Assert.Equal(rows, all.Count);
            var wholeTableSelectMs = selectWatch.Elapsed.TotalMilliseconds;
            all = [];
            GC.Collect();

            // ── Arm B: the same query through SQL, the way an application asks it ──
            var sqlBuildWatch = Stopwatch.StartNew();
            database.ExecuteSQL("CREATE VECTOR INDEX ix_docs_embedding ON docs(embedding) USING FLAT");
            sqlBuildWatch.Stop();

            for (var i = 0; i < WarmupQueries; i++)
            {
                Assert.Equal(K, database.ExecuteQuery(Sql(queries[i])).Count);
            }

            this._activity.Reset();
            var sqlTimes = new double[MeasuredQueries];
            var sqlRows = 0;
            var sqlWatch = new Stopwatch();
            for (var i = 0; i < MeasuredQueries; i++)
            {
                var sql = Sql(queries[WarmupQueries + i]);
                sqlWatch.Restart();
                var results = database.ExecuteQuery(sql);
                sqlWatch.Stop();
                sqlRows = results.Count;
                Assert.Equal(K, results.Count);
                sqlTimes[i] = sqlWatch.Elapsed.TotalMilliseconds;
            }

            var (sqlMedianMs, sqlQps) = Summarise(sqlTimes);

            return new ArmResult(
                arm,
                insertMs,
                buildMs,
                sqlBuildWatch.ElapsedMilliseconds,
                wholeTableSelectMs,
                materialised.WholeTableReads,
                materialised.RowsFromWholeTableReads,
                materialised.PointLookups,
                materialised.RowsFromPointLookups,
                optimizerMedianMs,
                optimizerQps,
                indexOnlyMedianMs,
                indexOnlyQps,
                sqlMedianMs,
                sqlQps,
                sqlRows,
                this._activity.Optimized,
                this._activity.Declined);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    /// <summary>Seeds the table with deterministic random vectors, inserted in batches.</summary>
    /// <param name="table">The table to fill.</param>
    /// <param name="rows">How many rows to insert.</param>
    /// <returns>The insert wall time in milliseconds.</returns>
    private static long Seed(ITable table, int rows)
    {
        // NOSONAR:S2245 - fixed-seed Random for reproducible measurement data (non-security).
        var random = new Random(42);
        var watch = Stopwatch.StartNew();
        var batch = new List<Dictionary<string, object>>(InsertBatchSize);

        for (var start = 0; start < rows; start += InsertBatchSize)
        {
            batch.Clear();
            var end = Math.Min(start + InsertBatchSize, rows);
            for (var i = start; i < end; i++)
            {
                var vector = new float[Dimensions];
                for (var d = 0; d < Dimensions; d++)
                {
                    vector[d] = (float)random.NextDouble();
                }

                batch.Add(new Dictionary<string, object>
                {
                    ["id"] = i,
                    ["body"] = "row-" + i.ToString(CultureInfo.InvariantCulture),
                    ["embedding"] = vector,
                });
            }

            table.InsertBatch(batch);
        }

        watch.Stop();
        return watch.ElapsedMilliseconds;
    }

    /// <summary>Creates the query vectors — deterministic, and identical for every arm.</summary>
    /// <param name="count">How many vectors to create.</param>
    /// <returns>The query vectors.</returns>
    private static float[][] CreateQueries(int count)
    {
        // NOSONAR:S2245 - fixed-seed Random for reproducible query vectors (non-security).
        var random = new Random(7);
        var queries = new float[count][];
        for (var q = 0; q < count; q++)
        {
            var vector = new float[Dimensions];
            for (var d = 0; d < Dimensions; d++)
            {
                vector[d] = (float)random.NextDouble();
            }

            queries[q] = vector;
        }

        return queries;
    }

    /// <summary>The SQL form of the measured query: a top-10 cosine search, the distance in the SELECT list.</summary>
    /// <param name="query">The query vector.</param>
    /// <returns>The statement text.</returns>
    private static string Sql(float[] query)
    {
        var literal = string.Join(",", query.Select(v => v.ToString("F6", CultureInfo.InvariantCulture)));
        return "SELECT id, body, vec_distance_cosine(embedding, '[" + literal + "]') AS distance " +
            $"FROM docs ORDER BY distance LIMIT {K.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>Median and throughput of a set of per-query timings.</summary>
    /// <param name="times">Per-query milliseconds.</param>
    /// <returns>The median in milliseconds and the queries per second of the whole loop.</returns>
    private static (double MedianMs, double Qps) Summarise(double[] times)
    {
        var sorted = times.OrderBy(t => t).ToArray();
        var median = sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
        var totalSeconds = times.Sum() / 1000.0;
        return (median, totalSeconds > 0 ? times.Length / totalSeconds : 0);
    }

    /// <summary>The row count for this run: <c>SCDB_VECTOR_ROW_FETCH_MEASURE_ROWS</c>, or 100 000.</summary>
    /// <returns>The row count.</returns>
    private static int ReadRowCount() =>
        int.TryParse(
            Environment.GetEnvironmentVariable(RowsVariable),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var rows) && rows > K
            ? rows
            : DefaultRows;

    /// <summary>Renders the numbers as the markdown block the performance notes quote.</summary>
    /// <param name="rows">The row count of this run.</param>
    /// <param name="arms">The measured arms.</param>
    /// <returns>The report text.</returns>
    private static string BuildReport(int rows, List<ArmResult> arms)
    {
        var text = new StringBuilder();
        text.AppendLine("## VectorQueryRowFetchMeasurement — SC-003 (issue #962, spec 016 E3)");
        text.AppendLine();
        text.AppendLine($"- Machine: {Environment.MachineName} · {Environment.ProcessorCount} logical cores · .NET {Environment.Version}");
        text.AppendLine($"- Run (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine(
            $"- Corpus: {rows} rows · {Dimensions} dims · k={K} · index FLAT · directory (multi-file) layout · " +
            $"{WarmupQueries} warm-up + {MeasuredQueries} measured queries per loop");
        text.AppendLine("- Query cache: off (EnableQueryCache=false); every other setting at its product default");
        text.AppendLine(
            "- Harness: `tests/SharpCoreDB.VectorSearch.Tests/VectorQueryRowFetchMeasurement.cs` " +
            $"(run with `{EnableVariable}=1`; counts with `CountingTable` and `CountingVectorOptimizer`)");
        text.AppendLine();
        text.AppendLine(
            "| Arm | Rows materialised per query (counted) | Whole-table reads | Point lookups | " +
            "Optimizer median ms | Optimizer qps | Index-only median ms | Index-only qps | " +
            "SQL median ms | SQL qps | SQL rows returned | Index build ms | Insert ms | Whole-table Select ms |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

        foreach (var arm in arms)
        {
            var materialised = arm.RowsFromPointLookups + arm.RowsFromWholeTableReads;
            text.AppendLine(
                $"| {arm.Arm} | {materialised} (point lookups {arm.RowsFromPointLookups}, " +
                $"whole-table {arm.RowsFromWholeTableReads}) | {arm.WholeTableReads} | {arm.PointLookups} | " +
                $"{arm.OptimizerMedianMs.ToString("F2", CultureInfo.InvariantCulture)} | " +
                $"{arm.OptimizerQps.ToString("F0", CultureInfo.InvariantCulture)} | " +
                $"{arm.IndexOnlyMedianMs.ToString("F2", CultureInfo.InvariantCulture)} | " +
                $"{arm.IndexOnlyQps.ToString("F0", CultureInfo.InvariantCulture)} | " +
                $"{arm.SqlMedianMs.ToString("F2", CultureInfo.InvariantCulture)} | " +
                $"{arm.SqlQps.ToString("F0", CultureInfo.InvariantCulture)} | " +
                $"{arm.SqlRowsReturned} | {arm.BuildMs} | {arm.InsertMs} | " +
                $"{arm.WholeTableSelectMs.ToString("F1", CultureInfo.InvariantCulture)} |");
        }

        text.AppendLine();
        foreach (var arm in arms)
        {
            text.AppendLine(
                $"- {arm.Arm}: the {MeasuredQueries} SQL queries went through the optimizer " +
                $"{arm.SqlOptimizedQueries} time(s) and were declined {arm.SqlDeclinedQueries} time(s).");
        }

        return text.ToString();
    }

    /// <summary>One arm's measured numbers.</summary>
    /// <param name="Arm">The arm's name.</param>
    /// <param name="InsertMs">Wall time to seed the rows.</param>
    /// <param name="BuildMs">Wall time for the optimizer's own index build over the counting table.</param>
    /// <param name="SqlBuildMs">Wall time for <c>CREATE VECTOR INDEX</c> through SQL.</param>
    /// <param name="WholeTableSelectMs">Wall time of one <c>table.Select()</c> — the read the pre-#962 query issued.</param>
    /// <param name="WholeTableReads">Whole-table reads one query issued.</param>
    /// <param name="RowsFromWholeTableReads">Rows returned by whole-table reads of one query.</param>
    /// <param name="PointLookups">Point lookups one query issued.</param>
    /// <param name="RowsFromPointLookups">Rows returned by the point lookups of one query.</param>
    /// <param name="OptimizerMedianMs">Median ms per optimizer query.</param>
    /// <param name="OptimizerQps">Queries per second of the optimizer loop.</param>
    /// <param name="IndexOnlyMedianMs">Median ms of the index search alone (no row fetch).</param>
    /// <param name="IndexOnlyQps">Queries per second of the index-only loop.</param>
    /// <param name="SqlMedianMs">Median ms per SQL query.</param>
    /// <param name="SqlQps">Queries per second of the SQL loop.</param>
    /// <param name="SqlRowsReturned">Rows the SQL query returned.</param>
    /// <param name="SqlOptimizedQueries">SQL queries the optimizer answered.</param>
    /// <param name="SqlDeclinedQueries">SQL queries the optimizer declined (the caller scanned).</param>
    private sealed record ArmResult(
        string Arm,
        long InsertMs,
        long BuildMs,
        long SqlBuildMs,
        double WholeTableSelectMs,
        int WholeTableReads,
        long RowsFromWholeTableReads,
        int PointLookups,
        long RowsFromPointLookups,
        double OptimizerMedianMs,
        double OptimizerQps,
        double IndexOnlyMedianMs,
        double IndexOnlyQps,
        double SqlMedianMs,
        double SqlQps,
        int SqlRowsReturned,
        int SqlOptimizedQueries,
        int SqlDeclinedQueries);

    /// <summary>The rows one query read, as <see cref="CountingTable"/> counted them.</summary>
    /// <param name="WholeTableReads">Whole-table reads issued.</param>
    /// <param name="RowsFromWholeTableReads">Rows those reads returned.</param>
    /// <param name="PointLookups">Point lookups issued.</param>
    /// <param name="RowsFromPointLookups">Rows those lookups returned.</param>
    internal readonly record struct CountedRows(
        int WholeTableReads,
        long RowsFromWholeTableReads,
        int PointLookups,
        long RowsFromPointLookups);
}

/// <summary>
/// The calls the engine made to the optimizer, shared across the per-database scoped wrappers — the activity record
/// <c>VectorIndexActivity</c> in <c>tests/SharpCoreDB.Tests/Vector/VectorIndexPersistenceTests.cs</c> keeps, reduced to
/// the two counters this measurement reads: how many queries the optimizer answered and how many it declined.
/// </summary>
internal sealed class VectorOptimizerActivity
{
    private int _optimized;
    private int _declined;

    /// <summary>Gets how many <c>ExecuteOptimized</c> calls answered with rows.</summary>
    internal int Optimized => Volatile.Read(ref this._optimized);

    /// <summary>Gets how many <c>ExecuteOptimized</c> calls declined (the caller scans instead).</summary>
    internal int Declined => Volatile.Read(ref this._declined);

    /// <summary>Zeroes the counters before the queries a measurement times.</summary>
    internal void Reset()
    {
        Interlocked.Exchange(ref this._optimized, 0);
        Interlocked.Exchange(ref this._declined, 0);
    }

    /// <summary>Records one optimizer answer.</summary>
    /// <param name="answered">Whether the optimizer returned rows (as opposed to declining).</param>
    internal void Record(bool answered)
    {
        if (answered)
        {
            Interlocked.Increment(ref this._optimized);
        }
        else
        {
            Interlocked.Increment(ref this._declined);
        }
    }
}

/// <summary>
/// Wraps the real optimizer so the measurement can tell an index-answered SQL query from one that fell back to the scan:
/// the decorator <c>CountingVectorOptimizer</c> in <c>tests/SharpCoreDB.Tests/Vector/VectorIndexPersistenceTests.cs</c>,
/// reduced to the counters this measurement needs.
/// </summary>
/// <param name="inner">The real optimizer.</param>
/// <param name="activity">The record shared across the per-database scoped wrappers.</param>
internal sealed class CountingVectorOptimizer(IVectorQueryOptimizer inner, VectorOptimizerActivity activity)
    : IVectorQueryOptimizer
{
    private readonly IVectorQueryOptimizer _inner = inner;
    private readonly VectorOptimizerActivity _activity = activity;

    /// <inheritdoc />
    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
        this._inner.CanOptimize(tableName, columnName, distanceFunctionName, limit);

    /// <inheritdoc />
    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt)
    {
        var results = this._inner.ExecuteOptimized(
            table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt);
        this._activity.Record(results is not null);
        return results;
    }

    /// <inheritdoc />
    public string GetExplainPlan(string tableName, string columnName) =>
        this._inner.GetExplainPlan(tableName, columnName);

    /// <inheritdoc />
    public void BuildIndex(ITable table, string tableName, string columnName, string indexType) =>
        this._inner.BuildIndex(table, tableName, columnName, indexType);

    /// <inheritdoc />
    public void BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        string indexType,
        IReadOnlyDictionary<string, string>? parameters) =>
        this._inner.BuildIndex(table, tableName, columnName, indexType, parameters);

    /// <inheritdoc />
    public void DropIndex(string tableName, string columnName) => this._inner.DropIndex(tableName, columnName);

    /// <inheritdoc />
    public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
        new CountingVectorOptimizer(this._inner.CreateScoped(databaseScope), this._activity);

    /// <inheritdoc />
    public byte[]? TrySerializeIndex(string tableName, string columnName) =>
        this._inner.TrySerializeIndex(tableName, columnName);

    /// <inheritdoc />
    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact) =>
        this._inner.LoadIndex(table, tableName, columnName, indexType, artifact);

    /// <inheritdoc />
    public VectorIndexIdentity? DescribeEngine(string indexType) => this._inner.DescribeEngine(indexType);
}

/// <summary>
/// Counts what a vector query reads from a table: the rows every whole-table read (<c>Select</c>,
/// <c>SelectIncludingRowId</c>) returns and the rows the point lookups (<c>FindByPrimaryKey</c>) return. The two calls
/// are the ones <c>FakeVectorTable</c> in <c>VectorQueryRowFetchTests</c> counts as <c>TableReads</c> and
/// <c>KeyLookups</c>; here they are counted in rows, over a real (encrypted or plaintext) table.
/// </summary>
/// <param name="inner">The real table.</param>
internal sealed class CountingTable(ITable inner) : ITable
{
    private readonly ITable _inner = inner;

    /// <summary>Gets how many whole-table reads the code under measurement issued.</summary>
    internal int WholeTableReads { get; private set; }

    /// <summary>Gets how many rows those whole-table reads returned.</summary>
    internal long RowsFromWholeTableReads { get; private set; }

    /// <summary>Gets how many point lookups by key the code under measurement issued.</summary>
    internal int PointLookups { get; private set; }

    /// <summary>Gets how many rows those point lookups returned.</summary>
    internal long RowsFromPointLookups { get; private set; }

    /// <summary>Zeroes the counters, so the next query is measured on its own.</summary>
    internal void Reset()
    {
        this.WholeTableReads = 0;
        this.RowsFromWholeTableReads = 0;
        this.PointLookups = 0;
        this.RowsFromPointLookups = 0;
    }

    /// <summary>Reads the counters.</summary>
    /// <returns>The counts so far.</returns>
    internal VectorQueryRowFetchMeasurement.CountedRows Snapshot() =>
        new(this.WholeTableReads, this.RowsFromWholeTableReads, this.PointLookups, this.RowsFromPointLookups);

    // ── Schema ──
    public string Name { get => this._inner.Name; set => this._inner.Name = value; }
    public List<string> Columns => this._inner.Columns;
    public List<DataType> ColumnTypes => this._inner.ColumnTypes;
    public string DataFile { get => this._inner.DataFile; set => this._inner.DataFile = value; }
    public int PrimaryKeyIndex => this._inner.PrimaryKeyIndex;
    public IReadOnlyList<int> PrimaryKeyOrdinals => this._inner.PrimaryKeyOrdinals;
    public bool HasInternalRowId => this._inner.HasInternalRowId;
    public List<bool> IsAuto => this._inner.IsAuto;
    public List<bool> IsNotNull => this._inner.IsNotNull;
    public List<object?> DefaultValues => this._inner.DefaultValues;
    public List<ForeignKeyConstraint> ForeignKeys => this._inner.ForeignKeys;
    public List<List<string>> UniqueConstraints => this._inner.UniqueConstraints;
    public List<CollationType> ColumnCollations => this._inner.ColumnCollations;
    public List<string?> ColumnLocaleNames => this._inner.ColumnLocaleNames;
    public SqlDialectKind SqlDialect => this._inner.SqlDialect;
    public StorageMode StorageMode { get => this._inner.StorageMode; set => this._inner.StorageMode = value; }
    public IIndex<string, long> Index { get => this._inner.Index; set => this._inner.Index = value; }
    public bool IsFixedWidthRecords => this._inner.IsFixedWidthRecords;

    // ── The counted reads ──
    public List<Dictionary<string, object>> Select(string? where = null, string? orderBy = null, bool asc = true) =>
        this.CountWholeTable(this._inner.Select(where, orderBy, asc));

    public List<Dictionary<string, object>> Select(string? where, string? orderBy, bool asc, bool noEncrypt) =>
        this.CountWholeTable(this._inner.Select(where, orderBy, asc, noEncrypt));

    public List<Dictionary<string, object>> SelectIncludingRowId(
        string? where, string? orderBy, bool asc, bool noEncrypt) =>
        this.CountWholeTable(this._inner.SelectIncludingRowId(where, orderBy, asc, noEncrypt));

    public Dictionary<string, object>? FindByPrimaryKey(object key)
    {
        this.PointLookups++;
        var row = this._inner.FindByPrimaryKey(key);
        if (row is not null)
        {
            this.RowsFromPointLookups++;
        }

        return row;
    }

    public bool MatchesPredicate(Dictionary<string, object> row, string? where) =>
        this._inner.MatchesPredicate(row, where);

    // ── Everything else delegates ──
    public void Insert(Dictionary<string, object> row) => this._inner.Insert(row);
    public long[] InsertBatch(List<Dictionary<string, object>> rows) => this._inner.InsertBatch(rows);
    public long[] InsertBatchFromBuffer(ReadOnlySpan<byte> encodedData, int rowCount) =>
        this._inner.InsertBatchFromBuffer(encodedData, rowCount);
    public void Update(string? where, Dictionary<string, object> updates) => this._inner.Update(where, updates);
    public void Delete(string? where) => this._inner.Delete(where);
    public List<Dictionary<string, object>> FindByIndex(string column, object value) =>
        this._inner.FindByIndex(column, value);
    public bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates) =>
        this._inner.UpdateByPrimaryKey(key, updates);
    public bool DeleteByPrimaryKey(object key) => this._inner.DeleteByPrimaryKey(key);
    public void CreateHashIndex(string columnName) => this._inner.CreateHashIndex(columnName);
    public void CreateHashIndex(string indexName, string columnName, bool isUnique = false) =>
        this._inner.CreateHashIndex(indexName, columnName, isUnique);
    public bool HasHashIndex(string columnName) => this._inner.HasHashIndex(columnName);
    public (int UniqueKeys, int TotalRows, double AvgRowsPerKey)? GetHashIndexStatistics(string columnName) =>
        this._inner.GetHashIndexStatistics(columnName);
    public void IncrementColumnUsage(string columnName) => this._inner.IncrementColumnUsage(columnName);
    public IReadOnlyDictionary<string, long> GetColumnUsage() => this._inner.GetColumnUsage();
    public void TrackAllColumnsUsage() => this._inner.TrackAllColumnsUsage();
    public void TrackColumnUsage(string columnName) => this._inner.TrackColumnUsage(columnName);
    public bool RemoveHashIndex(string columnName) => this._inner.RemoveHashIndex(columnName);
    public void ClearAllIndexes() => this._inner.ClearAllIndexes();
    public long GetCachedRowCount() => this._inner.GetCachedRowCount();
    public void RefreshRowCount() => this._inner.RefreshRowCount();
    public void CreateBTreeIndex(string columnName) => this._inner.CreateBTreeIndex(columnName);
    public void CreateBTreeIndex(string indexName, string columnName, bool isUnique = false) =>
        this._inner.CreateBTreeIndex(indexName, columnName, isUnique);
    public bool HasBTreeIndex(string columnName) => this._inner.HasBTreeIndex(columnName);
    public void Flush() => this._inner.Flush();
    public void AddColumn(ColumnDefinition columnDef) => this._inner.AddColumn(columnDef);
    public void DropColumn(string columnName) => this._inner.DropColumn(columnName);
    public void RenameColumn(string oldName, string newName) => this._inner.RenameColumn(oldName, newName);
    public void SetMetadata(string key, object value) => this._inner.SetMetadata(key, value);
    public object? GetMetadata(string key) => this._inner.GetMetadata(key);
    public bool RemoveMetadata(string key) => this._inner.RemoveMetadata(key);

    private List<Dictionary<string, object>> CountWholeTable(List<Dictionary<string, object>> rows)
    {
        this.WholeTableReads++;
        this.RowsFromWholeTableReads += rows.Count;
        return rows;
    }
}
