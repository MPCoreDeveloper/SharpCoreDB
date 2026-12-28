// <copyright file="DiskAnnScaleMeasurement.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage.Hybrid;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Issue #1080 (spec 016 E8, task T045) — the scale measurement behind the T046 decision: a DISKANN index over
/// <c>N</c> vectors (default 1 000 000, 128 dims) with the encrypted and <c>NoEncryptMode=true</c> arms side by side,
/// reporting process memory, build time, <see cref="IVectorIndex.EstimatedMemoryBytes"/> and query latency/qps, and —
/// with <c>quantization = sq8</c> + <c>rescore_depth</c> — the code footprint beside the float32 store.
/// <para>
/// <b>This class does nothing unless <c>SCDB_DISKANN_MEASURE=1</c> is set</b>, so the normal suite stays fast. A 1M run
/// seeds two databases, reads a million 128-dim vectors out of each, builds a Vamana graph per arm (and, unless told
/// otherwise, a quantized one beside it) and times a few hundred queries. The numbers are written to the file named by
/// <c>SCDB_DISKANN_MEASURE_OUT</c> and to standard output, and <c>docs/Vectors/PERFORMANCE_NOTES.md</c> §8 quotes that
/// file.
/// </para>
/// <para>
/// <b>Knobs (all optional):</b> <c>SCDB_DISKANN_MEASURE_ROWS</c> (default 1 000 000),
/// <c>SCDB_DISKANN_MEASURE_QUERIES</c> (default 200 measured + 20 warm-up),
/// <c>SCDB_DISKANN_MEASURE_ARMS</c> (<c>encrypted,plain</c> by default; list either or both),
/// <c>SCDB_DISKANN_MEASURE_FLOAT</c> (default <c>1</c>: the <c>quantization = none</c> row),
/// <c>SCDB_DISKANN_MEASURE_SQ8</c> (default <c>1</c>: the <c>sq8</c> + <c>rescore_depth</c> row) and
/// <c>SCDB_DISKANN_MEASURE_OUT</c> (the report file). The two row switches exist so a 1M run can be split: one process
/// per row keeps a single graph in memory at a time and lets a long run be resumed without repeating the other half.
/// </para>
/// <para>
/// <b>What the arms mean here.</b> The graph itself is pure in-memory arithmetic over <c>float[]</c> and knows nothing
/// about encryption; the arms differ in what the <i>database</i> does around it — the seeding inserts, the vector reads
/// the build performs (<c>table.SelectIncludingRowId</c>), and the k row lookups every optimized query resolves its
/// hits with. The index-only numbers are therefore expected to be equal in both arms, and the optimizer (SQL-shaped)
/// numbers are where an encryption cost can show up.
/// </para>
/// </summary>
public sealed class DiskAnnScaleMeasurement : IDisposable
{
    private const string EnableVariable = "SCDB_DISKANN_MEASURE";
    private const string OutputVariable = "SCDB_DISKANN_MEASURE_OUT";
    private const string RowsVariable = "SCDB_DISKANN_MEASURE_ROWS";
    private const string QueriesVariable = "SCDB_DISKANN_MEASURE_QUERIES";
    private const string ArmsVariable = "SCDB_DISKANN_MEASURE_ARMS";
    private const string FloatVariable = "SCDB_DISKANN_MEASURE_FLOAT";
    private const string Sq8Variable = "SCDB_DISKANN_MEASURE_SQ8";

    private const int DefaultRows = 1_000_000;
    private const int DefaultMeasuredQueries = 200;
    private const int Dimensions = 128;
    private const int K = 10;
    private const int InsertBatchSize = 1_000;
    private const int WarmupQueries = 20;

    // The graph the notes already have a recall/latency curve for (§1.2: dims=128, R=32, L_build=64, L_search=128), so
    // the build time reported here is the build time of a graph whose quality was measured before.
    private const int MaxNeighbors = 32;
    private const int ConstructionListSize = 64;
    private const int QueryListSize = 128;
    private const int BuildPasses = 2;
    private const int RescoreDepth = 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DiskAnnMeasure_{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;

    /// <summary>Registers the engine, exactly as <c>VectorQueryRowFetchMeasurement</c> does.</summary>
    public DiskAnnScaleMeasurement()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();
        this._provider = services.BuildServiceProvider();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this._provider.Dispose();

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory holding two multi-hundred-megabyte databases.
        }
        catch (UnauthorizedAccessException)
        {
            // Same: the numbers are already written, a leaked temp directory must not fail the run.
        }
    }

    /// <summary>
    /// Runs the T045 measurement when <c>SCDB_DISKANN_MEASURE=1</c> is set: a DISKANN index over <c>N</c> vectors
    /// (default 1 000 000, 128 dims) in the encrypted and <c>NoEncryptMode=true</c> arms, each with the float32 row and
    /// the <c>sq8</c> row beside it.
    /// </summary>
    [Fact]
    public void Measure_DiskAnnIndex_AtScale_EncryptedAndNoEncryptModeSideBySide()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) is not ("1" or "true" or "TRUE"))
        {
            return;
        }

        var rows = ReadInt(RowsVariable, DefaultRows, minimum: K + 1);
        var measured = ReadInt(QueriesVariable, DefaultMeasuredQueries, minimum: 1);
        var arms = ReadArms();
        var withFloat = ReadFlag(FloatVariable, defaultOn: true);
        var withSq8 = ReadFlag(Sq8Variable, defaultOn: true);
        var queries = CreateQueries(WarmupQueries + measured);
        Directory.CreateDirectory(this._root);

        var results = new List<ArmResult>();
        foreach (var (arm, noEncrypt) in arms)
        {
            results.Add(this.MeasureArm(arm, noEncrypt, rows, queries, measured, withFloat, withSq8));
        }

        var report = BuildReport(rows, measured, results);
        var outputPath = Environment.GetEnvironmentVariable(OutputVariable);
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            File.WriteAllText(outputPath, report);
        }

        Console.WriteLine(report);

        // The report is on disk before any of these fire: a failed expectation must not cost the numbers.
        foreach (var arm in results)
        {
            foreach (var index in arm.Indexes)
            {
                Assert.Equal(rows, index.Vectors);
                Assert.Equal(0, index.UnresolvedAnswers);
                Assert.Equal(0, index.ShortAnswers);
            }
        }
    }

    /// <summary>Seeds one database for one encryption arm and measures every traversal row it was asked for.</summary>
    /// <param name="arm">The arm's name, for the report.</param>
    /// <param name="noEncrypt">Whether the arm runs with <c>NoEncryptMode=true</c>.</param>
    /// <param name="rows">How many rows to seed.</param>
    /// <param name="queries">The query vectors, the same ones for every arm.</param>
    /// <param name="measured">How many queries to time per loop.</param>
    /// <param name="withFloat">Whether to measure the <c>quantization = none</c> row.</param>
    /// <param name="withSq8">Whether to measure the <c>sq8</c> + <c>rescore_depth</c> row.</param>
    /// <returns>Everything the report prints for this arm.</returns>
    private ArmResult MeasureArm(
        string arm,
        bool noEncrypt,
        int rows,
        float[][] queries,
        int measured,
        bool withFloat,
        bool withSq8)
    {
        // Product defaults, with one change: the query cache is off. A cached answer would time a dictionary lookup
        // instead of a query (EnableQueryCache defaults to true) and neither arm would be measuring the engine.
        var config = new DatabaseConfig { NoEncryptMode = noEncrypt, EnableQueryCache = false };
        var path = Path.Combine(this._root, noEncrypt ? "plaintext" : "encrypted");
        var database = this._provider.GetRequiredService<DatabaseFactory>()
            .Create(path, "pw", isReadOnly: false, config: config);

        try
        {
            database.ExecuteSQL(
                $"CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT, embedding VECTOR({Dimensions}))");
            Assert.True(database.TryGetTable("docs", out var table));

            Progress($"{arm}: seeding {rows} rows in {path} …");
            var insertMs = Seed(table, rows);
            ForceGc();
            var seededWorkingSet = WorkingSet();

            var indexes = new List<IndexResult>();
            using var manager = new VectorIndexManager(new VectorSearchOptions());
            var optimizer = new VectorQueryOptimizer(manager);

            if (withFloat)
            {
                indexes.Add(MeasureIndex(
                    table,
                    manager,
                    optimizer,
                    "none",
                    DiskAnnQuantization.None,
                    rescoreDepth: 0,
                    rows,
                    queries,
                    measured,
                    seededWorkingSet));
                DropIndex(manager);
            }

            if (withSq8)
            {
                indexes.Add(MeasureIndex(
                    table,
                    manager,
                    optimizer,
                    "sq8",
                    DiskAnnQuantization.Scalar8,
                    RescoreDepth,
                    rows,
                    queries,
                    measured,
                    seededWorkingSet));
                DropIndex(manager);
            }

            return new ArmResult(arm, insertMs, seededWorkingSet, indexes);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    /// <summary>Builds one index over the table's vectors and measures it.</summary>
    /// <param name="table">The table the vectors live in.</param>
    /// <param name="manager">The index manager to build through.</param>
    /// <param name="optimizer">The optimizer that answers a query over the built index.</param>
    /// <param name="traversal">The traversal row's name (<c>none</c> or <c>sq8</c>).</param>
    /// <param name="quantization">The traversal index to build.</param>
    /// <param name="rescoreDepth">The re-score depth (<c>0</c> for an exact traversal).</param>
    /// <param name="rows">How many rows the table holds.</param>
    /// <param name="queries">The query vectors.</param>
    /// <param name="measured">How many queries to time.</param>
    /// <param name="seededWorkingSet">Working set after seeding, before this index existed.</param>
    /// <returns>The row's numbers.</returns>
    private static IndexResult MeasureIndex(
        ITable table,
        VectorIndexManager manager,
        VectorQueryOptimizer optimizer,
        string traversal,
        DiskAnnQuantization quantization,
        int rescoreDepth,
        int rows,
        float[][] queries,
        int measured,
        long seededWorkingSet)
    {
        var config = new DiskAnnConfig
        {
            Dimensions = Dimensions,
            MaxNeighbors = MaxNeighbors,
            ConstructionSearchListSize = ConstructionListSize,
            QuerySearchListSize = QueryListSize,
            BuildPasses = BuildPasses,
            Quantization = quantization,
            RescoreDepth = rescoreDepth,
        };

        Progress($"building the {traversal} index over {rows} rows (values in {quantization}, rescore {rescoreDepth}) …");

        // The build the manager does: read every row (the encrypted arm decrypts), coerce each vector and append it. The
        // Vamana graph itself is built lazily by the first search, so the two halves are timed apart.
        var watch = Stopwatch.StartNew();
        var index = manager.BuildIndex(
            table, "docs", "embedding", VectorIndexType.DiskAnn, config: null, diskAnn: config);
        var readMs = watch.ElapsedMilliseconds;
        Progress($"  rows read + populated in {readMs} ms · graph build starting …");

        var graph = (DiskAnnIndex)index;
        watch.Restart();
        var first = graph.Search(queries[0], K, QueryListSize);
        watch.Stop();
        var graphBuildMs = watch.ElapsedMilliseconds;
        Assert.Equal(K, first.Count);
        Progress($"  graph built in {graphBuildMs} ms · {graph.EstimatedMemoryBytes} B estimated · queries next");

        ForceGc();
        var gcBytes = GC.GetTotalMemory(forceFullCollection: false);
        var workingSet = WorkingSet();
        var peakWorkingSet = PeakWorkingSet();

        var estimated = graph.EstimatedMemoryBytes;
        var floats = graph.FullPrecisionVectorBytes;
        var codes = graph.TraversalCodeBytes;
        var calibration = graph.QuantizerCalibrationBytes;

        var (indexMedianMs, indexQps, optimizerMedianMs, optimizerQps, unresolved, shortAnswers) =
            TimeQueries(table, optimizer, graph, queries, measured);
        ForceGc();

        Progress(
            $"  done: index-only {indexMedianMs.ToString("F3", CultureInfo.InvariantCulture)} ms / " +
            $"{indexQps.ToString("F0", CultureInfo.InvariantCulture)} qps · optimizer " +
            $"{optimizerMedianMs.ToString("F3", CultureInfo.InvariantCulture)} ms / " +
            $"{optimizerQps.ToString("F0", CultureInfo.InvariantCulture)} qps");

        return new IndexResult(
            traversal,
            graph.Count,
            graph.IsQuantized,
            graphBuildMs,
            readMs,
            estimated,
            floats,
            codes,
            calibration,
            gcBytes,
            workingSet,
            peakWorkingSet,
            workingSet - seededWorkingSet,
            indexMedianMs,
            indexQps,
            optimizerMedianMs,
            optimizerQps,
            unresolved,
            shortAnswers);
    }

    /// <summary>Drops the live index and gives its memory back before the next row is built.</summary>
    /// <param name="manager">The index manager holding it.</param>
    private static void DropIndex(VectorIndexManager manager)
    {
        manager.DropIndex("docs", "embedding");
        ForceGc();
    }

    /// <summary>
    /// Times the two query loops: the index search alone and the optimizer's search + k row lookups. The optimizer is the
    /// application's query path — it resolves every hit with a <c>FindByPrimaryKey</c> (a decrypt per row in the
    /// encrypted arm) and copies the row, so it is where an encryption cost can show up.
    /// </summary>
    /// <param name="table">The table the rows live in.</param>
    /// <param name="optimizer">The optimizer answering over the index under measurement.</param>
    /// <param name="graph">The index under measurement.</param>
    /// <param name="queries">The query vectors.</param>
    /// <param name="measured">How many queries to time per loop.</param>
    /// <returns>Median and qps of both loops, plus the answers that declined or came back short.</returns>
    private static (double IndexMedianMs, double IndexQps, double OptimizerMedianMs, double OptimizerQps, int Unresolved, int Short)
        TimeQueries(
            ITable table,
            VectorQueryOptimizer optimizer,
            DiskAnnIndex graph,
            float[][] queries,
            int measured)
    {
        var watch = new Stopwatch();

        // Warm-up absorbs the JIT and the first touch of the traversal scratch; the timed loop takes a fresh query
        // vector each iteration.
        for (var i = 0; i < WarmupQueries; i++)
        {
            Assert.Equal(K, graph.Search(queries[i], K, QueryListSize).Count);
        }

        var indexTimes = new double[measured];
        for (var i = 0; i < measured; i++)
        {
            watch.Restart();
            var hits = graph.Search(queries[WarmupQueries + i], K, QueryListSize);
            watch.Stop();
            Assert.Equal(K, hits.Count);
            indexTimes[i] = watch.Elapsed.TotalMilliseconds;
        }

        var (indexMedianMs, indexQps) = Summarise(indexTimes);

        Progress($"  timing the optimizer loop ({measured} queries, index + {K} row lookups) …");
        for (var i = 0; i < WarmupQueries; i++)
        {
            Assert.NotNull(optimizer.ExecuteOptimized(
                table, "docs", "embedding", "VEC_DISTANCE_COSINE", queries[i], K, noEncrypt: false));
        }

        var optimizerTimes = new double[measured];
        var unresolved = 0;
        var shortAnswers = 0;
        for (var i = 0; i < measured; i++)
        {
            watch.Restart();
            var answer = optimizer.ExecuteOptimized(
                table, "docs", "embedding", "VEC_DISTANCE_COSINE", queries[WarmupQueries + i], K, noEncrypt: false);
            watch.Stop();
            if (answer is null)
            {
                unresolved++;
            }
            else if (answer.Count != K)
            {
                shortAnswers++;
            }

            optimizerTimes[i] = watch.Elapsed.TotalMilliseconds;
        }

        var (optimizerMedianMs, optimizerQps) = Summarise(optimizerTimes);
        return (indexMedianMs, indexQps, optimizerMedianMs, optimizerQps, unresolved, shortAnswers);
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

            if ((start / InsertBatchSize) % 50 == 49)
            {
                Progress(
                    $"  … {end} rows inserted ({watch.ElapsedMilliseconds} ms, {WorkingSet() / (1024 * 1024)} MB working set)");
            }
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

    /// <summary>Collects once, so a memory reading is not dominated by garbage the build left behind.</summary>
    private static void ForceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>The process's working set right now, in bytes.</summary>
    /// <returns>The working set.</returns>
    private static long WorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.WorkingSet64;
    }

    /// <summary>The process's peak working set, in bytes.</summary>
    /// <returns>The peak working set.</returns>
    private static long PeakWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.PeakWorkingSet64;
    }

    /// <summary>Writes one progress line to standard output, so a long background run can be watched.</summary>
    /// <param name="message">The line to write.</param>
    private static void Progress(string message) =>
        Console.WriteLine($"[diskann-measure {DateTime.UtcNow:HH:mm:ss}] {message}");

    /// <summary>Reads an integer knob, falling back to the default when it is unset or unusable.</summary>
    /// <param name="variable">The environment variable.</param>
    /// <param name="fallback">The value to use when the variable is unset or unusable.</param>
    /// <param name="minimum">The smallest accepted value.</param>
    /// <returns>The knob's value.</returns>
    private static int ReadInt(string variable, int fallback, int minimum) =>
        int.TryParse(
            Environment.GetEnvironmentVariable(variable),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value) && value >= minimum
            ? value
            : fallback;

    /// <summary>Reads a boolean knob.</summary>
    /// <param name="variable">The environment variable.</param>
    /// <param name="defaultOn">The value to use when the variable is unset.</param>
    /// <returns>Whether the knob is on.</returns>
    private static bool ReadFlag(string variable, bool defaultOn) =>
        Environment.GetEnvironmentVariable(variable) switch
        {
            null or "" => defaultOn,
            "1" or "true" or "TRUE" or "on" => true,
            _ => false,
        };

    /// <summary>
    /// The arms to measure: <c>encrypted</c> and/or <c>plain</c> from <c>SCDB_DISKANN_MEASURE_ARMS</c>, both when
    /// unset.
    /// </summary>
    /// <returns>The selected arms, encrypted first.</returns>
    private static List<(string Name, bool NoEncrypt)> ReadArms()
    {
        var selected = Environment.GetEnvironmentVariable(ArmsVariable);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return BothArms();
        }

        var arms = new List<(string, bool)>();
        foreach (var part in selected.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("encrypted", StringComparison.OrdinalIgnoreCase))
            {
                arms.Add(("encrypted (default)", false));
            }
            else if (part.Equals("plain", StringComparison.OrdinalIgnoreCase))
            {
                arms.Add(("NoEncryptMode=true", true));
            }
        }

        return arms.Count > 0 ? arms : BothArms();
    }

    /// <summary>The two arms of the measurement, encrypted first.</summary>
    /// <returns>The two arms.</returns>
    private static List<(string Name, bool NoEncrypt)> BothArms() =>
        [("encrypted (default)", false), ("NoEncryptMode=true", true)];

    /// <summary>Formats a byte count with thousands separators.</summary>
    /// <param name="bytes">The value to format.</param>
    /// <returns>The formatted count.</returns>
    private static string N(long bytes) => bytes.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Formats a byte count in MiB.</summary>
    /// <param name="bytes">The value to format.</param>
    /// <returns>The formatted count in MiB.</returns>
    private static string Mb(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>Formats a number invariantly.</summary>
    /// <param name="value">The value to format.</param>
    /// <param name="format">The format string.</param>
    /// <returns>The formatted value.</returns>
    private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Renders the numbers as the markdown block the performance notes quote.</summary>
    /// <param name="rows">The row count of this run.</param>
    /// <param name="measured">How many queries were timed per loop.</param>
    /// <param name="arms">The measured arms.</param>
    /// <returns>The report text.</returns>
    private static string BuildReport(int rows, int measured, List<ArmResult> arms)
    {
        var text = new StringBuilder();
        text.AppendLine("## DiskAnnScaleMeasurement — T045 (issue #1080, spec 016 E8)");
        text.AppendLine();
        text.AppendLine(
            $"- Machine: {Environment.MachineName} · {Environment.ProcessorCount} logical cores · " +
            $".NET {Environment.Version} · {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024)} MB " +
            "available to the process");
        text.AppendLine($"- Run (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        text.AppendLine(
            $"- Corpus: {rows} rows · {Dimensions} dims · uniform random · k={K} · cosine · DISKANN R={MaxNeighbors} " +
            $"L_build={ConstructionListSize} L_search={QueryListSize} passes={BuildPasses} · {WarmupQueries} warm-up + " +
            $"{measured} measured queries per loop");
        text.AppendLine(
            $"- Quantized row: quantization=sq8, rescore_depth={RescoreDepth} (codes beside the float32 store)");
        text.AppendLine(
            "- Query cache: off (EnableQueryCache=false); directory (multi-file) layout; every other setting at its " +
            "product default");
        text.AppendLine(
            $"- Harness: `tests/SharpCoreDB.VectorSearch.Tests/DiskAnnScaleMeasurement.cs` (run with `{EnableVariable}=1`)");
        text.AppendLine();

        text.AppendLine(
            "| Arm | Traversal | EstimatedMemoryBytes | Bytes/vector | float32 store | sq8 codes | calibration | " +
            "GC heap MB | Working set MB | Peak WS MB | WS delta MB | Insert ms | Index read+publish ms | " +
            "Graph build ms |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

        foreach (var arm in arms)
        {
            foreach (var index in arm.Indexes)
            {
                text.AppendLine(
                    $"| {arm.Arm} | {index.Traversal} | {N(index.EstimatedBytes)} | " +
                    $"{Number((double)index.EstimatedBytes / index.Vectors, "F0")} | {N(index.FloatBytes)} | " +
                    $"{N(index.CodeBytes)} | {N(index.CalibrationBytes)} | " +
                    $"{Mb(index.GcHeapBytes)} | {Mb(index.WorkingSetBytes)} | {Mb(index.PeakWorkingSetBytes)} | " +
                    $"{Mb(index.WorkingSetDeltaBytes)} | {arm.InsertMs} | {index.ReadMs} | {index.GraphBuildMs} |");
            }
        }

        text.AppendLine();
        text.AppendLine(
            "| Arm | Traversal | Index-only median ms | Index-only qps | Optimizer median ms | Optimizer qps | " +
            "Unresolved answers | Short answers |");
        text.AppendLine("|---|---|---|---|---|---|---|---|");

        foreach (var arm in arms)
        {
            foreach (var index in arm.Indexes)
            {
                text.AppendLine(
                    $"| {arm.Arm} | {index.Traversal} | {Number(index.IndexMedianMs, "F3")} | " +
                    $"{Number(index.IndexQps, "F0")} | {Number(index.OptimizerMedianMs, "F3")} | " +
                    $"{Number(index.OptimizerQps, "F0")} | {index.UnresolvedAnswers} | {index.ShortAnswers} |");
            }
        }

        text.AppendLine();
        text.AppendLine("Reading the columns:");
        text.AppendLine(
            "- **Graph build** is the first `Search` over the freshly populated index: the Vamana graph is built lazily " +
            "there, so the figure is the build plus that one query (~1 ms).");
        text.AppendLine(
            "- **Index read+publish** is `VectorIndexManager.BuildIndex`: every row read (the encrypted arm decrypts), " +
            "each vector coerced and appended, the manifest published.");
        text.AppendLine(
            "- **Index-only** is `DiskAnnIndex.Search(q, k, L_search)` with no row fetch behind it; **optimizer** is " +
            "`VectorQueryOptimizer.ExecuteOptimized` — the same search plus the k `FindByPrimaryKey` lookups and the " +
            "row copies an application query pays.");
        text.AppendLine(
            "- **float32 store** is `FullPrecisionVectorBytes` (N × dims × 4 B), **sq8 codes** is `TraversalCodeBytes` " +
            "(N × dims × 1 B), **calibration** is `QuantizerCalibrationBytes`; `EstimatedMemoryBytes` is the index's own " +
            "estimate over vectors, ids, codes, calibration, adjacency and its 256 B header.");
        text.AppendLine(
            "- **Working set** is `Process.WorkingSet64` after a forced collection, **GC heap** is `GC.GetTotalMemory`; " +
            "**WS delta** is the working set after this build against the working set after seeding.");
        text.AppendLine("- No SQL loop here: this measures the index and the row-fetch path, not the parser (§7 does).");
        text.AppendLine();

        return text.ToString();
    }

    /// <summary>One arm's measured numbers.</summary>
    /// <param name="Arm">The arm's name.</param>
    /// <param name="InsertMs">Wall time to seed the rows.</param>
    /// <param name="SeededWorkingSetBytes">Working set after seeding, before any index existed.</param>
    /// <param name="Indexes">One row per traversal measured in this arm.</param>
    private sealed record ArmResult(
        string Arm,
        long InsertMs,
        long SeededWorkingSetBytes,
        List<IndexResult> Indexes);

    /// <summary>One traversal row's measured numbers.</summary>
    /// <param name="Traversal">The traversal row (<c>none</c> or <c>sq8</c>).</param>
    /// <param name="Vectors">How many vectors the index holds.</param>
    /// <param name="IsQuantized">Whether the traversal read sq8 codes.</param>
    /// <param name="GraphBuildMs">Wall time of the Vamana build (plus the query that triggered it).</param>
    /// <param name="ReadMs">Wall time of the manager's build: rows read, vectors appended, manifest published.</param>
    /// <param name="EstimatedBytes"><c>EstimatedMemoryBytes</c>.</param>
    /// <param name="FloatBytes"><c>FullPrecisionVectorBytes</c>.</param>
    /// <param name="CodeBytes"><c>TraversalCodeBytes</c>.</param>
    /// <param name="CalibrationBytes"><c>QuantizerCalibrationBytes</c>.</param>
    /// <param name="GcHeapBytes"><c>GC.GetTotalMemory</c> after the build.</param>
    /// <param name="WorkingSetBytes">Working set after the build.</param>
    /// <param name="PeakWorkingSetBytes">Peak working set so far.</param>
    /// <param name="WorkingSetDeltaBytes">Working set against the post-seed baseline.</param>
    /// <param name="IndexMedianMs">Median ms of the index-only loop.</param>
    /// <param name="IndexQps">Queries per second of the index-only loop.</param>
    /// <param name="OptimizerMedianMs">Median ms of the optimizer loop.</param>
    /// <param name="OptimizerQps">Queries per second of the optimizer loop.</param>
    /// <param name="UnresolvedAnswers">Optimizer queries that declined to answer (the caller would scan).</param>
    /// <param name="ShortAnswers">Optimizer queries that answered with fewer than k rows.</param>
    private sealed record IndexResult(
        string Traversal,
        int Vectors,
        bool IsQuantized,
        long GraphBuildMs,
        long ReadMs,
        long EstimatedBytes,
        long FloatBytes,
        long CodeBytes,
        long CalibrationBytes,
        long GcHeapBytes,
        long WorkingSetBytes,
        long PeakWorkingSetBytes,
        long WorkingSetDeltaBytes,
        double IndexMedianMs,
        double IndexQps,
        double OptimizerMedianMs,
        double OptimizerQps,
        int UnresolvedAnswers,
        int ShortAnswers);
}
