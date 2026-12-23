// <copyright file="DeleteMixedWorkloadBenchmark.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Benchmarks;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #885 part 2: DELETE-only and mixed-workload (70R/20U/10D) point-operation benchmarks. Run
/// standalone with <c>BenchmarkRunner.Run&lt;DeleteMixedWorkloadBenchmark&gt;()</c>, or together with the
/// engine's <c>DatabaseEventSource</c> counters (see #885) under <c>dotnet-counters monitor</c> to isolate
/// lock contention on the index/free-space structures across READ/UPDATE/DELETE.
/// </summary>
[SimpleJob(launchCount: 1, warmupCount: 3, iterationCount: 10)]
[MemoryDiagnoser]
public class DeleteMixedWorkloadBenchmark
{
    private const int OpsPerInvoke = 5_000;

    private IDatabase _db = null!;
    private string _tempPath = null!;
    private int[] _ids = null!;
    private readonly Random _random = new(42); // NOSONAR:S2245 - fixed-seed Random for reproducible benchmark data.

    [Params(10_000)]
    public int RowCount { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _tempPath = Path.Combine(Path.GetTempPath(), $"scdb_delete_bench_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempPath);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _db = factory.Create(_tempPath, "BenchmarkPassword123!");

        _db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score DECIMAL)");
        _ids = Enumerable.Range(1, RowCount).ToArray();
        InsertAllRows();
    }

    /// <summary>
    /// Rebuilds the dataset before every iteration so each iteration measures the same work over a full
    /// table (this runs outside the measured region).
    /// </summary>
    [IterationSetup]
    public void IterationSetup()
    {
        _db.ExecuteSQL("DELETE FROM docs");
        InsertAllRows();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        (_db as IDisposable)?.Dispose();
        try
        {
            Directory.Delete(_tempPath, true);
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }

    [Benchmark]
    public int DeleteByPrimaryKey()
    {
        int deleted = 0;
        for (int i = 0; i < OpsPerInvoke; i++)
        {
            if (_db.DeleteByPrimaryKey("docs", _ids[i]))
            {
                deleted++;
            }
        }

        return deleted;
    }

    [Benchmark]
    public int DeleteBySql()
    {
        int deleted = 0;
        for (int i = 0; i < OpsPerInvoke; i++)
        {
            _db.ExecuteSQL($"DELETE FROM docs WHERE id = {_ids[i]}");
            deleted++;
        }

        return deleted;
    }

    [Benchmark]
    public int MixedWorkload70Read20Update10Delete()
    {
        int ops = 0;
        for (int i = 0; i < OpsPerInvoke; i++)
        {
            int bucket = _random.Next(100);
            int id = _ids[_random.Next(RowCount)];

            if (bucket < 70)
            {
                _ = _db.ExecuteQuery($"SELECT * FROM docs WHERE id = {id}");
            }
            else if (bucket < 90)
            {
                _db.UpdateByPrimaryKey("docs", id, new Dictionary<string, object> { ["score"] = _random.NextDouble() * 100.0 });
            }
            else
            {
                _db.DeleteByPrimaryKey("docs", id);
            }

            ops++;
        }

        return ops;
    }

    private void InsertAllRows()
    {
        // Insert in one batch (the canonical fast path) so setup stays out of the measured region.
        var statements = new List<string>(RowCount);
        for (int i = 1; i <= RowCount; i++)
        {
            statements.Add($"INSERT INTO docs VALUES ({i}, 'Doc{i}', {(i * 0.5).ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        }

        _db.ExecuteBatchSQL(statements);
    }
}
