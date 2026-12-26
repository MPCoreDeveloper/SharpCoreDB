// <copyright file="CoveringIndexRangeBenchmarkTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The measurement the issue asks for before the B-tree covering payload lands (issue #932, "measure first"): the row
/// read a covered range scan avoids on a wide table. Two statements over the same indexed range are measured side by
/// side — <c>SELECT c1 …</c> (covered once the payload lands) and <c>SELECT payload …</c> (always reads the row) — so
/// the difference is the decoded row itself, not the index or the parser.
/// <para>
/// Tags: <c>Performance</c> (excluded from the default CI filter); run it with
/// <c>SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~CoveringIndexRangeBenchmarkTests'</c>.
/// </para>
/// </summary>
[Trait("Category", "Performance")]
public sealed class CoveringIndexRangeBenchmarkTests : IDisposable
{
    private const int RowCount = 20_000;
    private const int RangeWidth = 100;
    private const int Repetitions = 15;

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CoverBench_{Guid.NewGuid():N}");

    public CoveringIndexRangeBenchmarkTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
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
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void CoveredRangeScan_vs_RowRead_OnAWideTable()
    {
        var db = _factory.Create(Path.Combine(_root, "bench"), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, k INTEGER, c1 INTEGER, c2 INTEGER, payload TEXT)");
            InsertRows(db);
            db.ExecuteSQL("CREATE INDEX ix_t_k ON t (k) USING BTREE INCLUDE (c1, c2)");

            const string coveredSql = "SELECT c1 FROM t WHERE k BETWEEN 100 AND 199";
            const string rowSql = "SELECT payload FROM t WHERE k BETWEEN 100 AND 199";

            // Warm up both shapes (index build, plan cache, JIT).
            db.ExecuteQuery(coveredSql);
            db.ExecuteQuery(rowSql);

            var covered = Measure(db, coveredSql);
            var row = Measure(db, rowSql);

            Console.WriteLine($"[covering-bench] rows={RowCount} range={RangeWidth} reps={Repetitions} payload=200 chars");
            Console.WriteLine($"[covering-bench] covered-shape SELECT c1:      median {covered.MedianUs,8:F1} us/op  (min {covered.MinUs:F1}, rows {covered.Rows})");
            Console.WriteLine($"[covering-bench] row-shape     SELECT payload: median {row.MedianUs,8:F1} us/op  (min {row.MinUs:F1}, rows {row.Rows})");
            Console.WriteLine($"[covering-bench] ratio row/covered = {row.MedianUs / covered.MedianUs:F2}x");

            Assert.Equal(RangeWidth, covered.Rows);
            Assert.Equal(RangeWidth, row.Rows);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void InsertRows(IDatabase db)
    {
        var payload = new string('x', 200);
        var batch = new StringBuilder();
        for (int start = 1; start <= RowCount; start += 500)
        {
            batch.Clear();
            batch.Append("INSERT INTO t (id, k, c1, c2, payload) VALUES ");
            for (int i = start; i < start + 500 && i <= RowCount; i++)
            {
                if (i > start)
                {
                    batch.Append(',');
                }

                batch.Append($"({i}, {i}, {i * 2}, {i * 3}, '{payload}')");
            }

            db.ExecuteSQL(batch.ToString());
        }
    }

    private static (double MedianUs, double MinUs, int Rows) Measure(IDatabase db, string sql)
    {
        var samples = new List<double>(Repetitions);
        int rows = 0;
        for (int rep = 0; rep < Repetitions; rep++)
        {
            var watch = Stopwatch.StartNew();
            var result = db.ExecuteQuery(sql);
            watch.Stop();
            rows = result.Count;
            samples.Add(watch.Elapsed.TotalMicroseconds);
        }

        samples.Sort();
        return (samples[samples.Count / 2], samples[0], rows);
    }
}
