// <copyright file="ExecuteBatchIssue1059Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #1059: <c>ExecuteBatchSQL</c> on the single-file layout (and, where the grouped batch path is shared, on
/// directory storage) must honour the SQL the caller wrote.
/// <para>
/// Three reproduced defects. (1) <c>INSERT … ON CONFLICT (id) DO UPDATE SET note = excluded.note</c> was claimed by
/// the single-file INSERT fast-path parser, which took <c>LastIndexOf(')')</c> of the whole statement — the closing
/// parenthesis of <c>(id)</c> — as the end of the VALUES tuple, so the tail of the statement became the value and the
/// conflict clause was dropped. (2) The single-file batch grouped inserts, then updates, then everything else, so a
/// <c>[DELETE …, INSERT …]</c> batch inserted the row first and deleted it (or failed on the key). (3) an
/// <c>INSERT OR REPLACE</c> of a row whose nullable columns become <c>NULL</c> hung the batch.
/// </para>
/// </summary>
public sealed class ExecuteBatchIssue1059Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public ExecuteBatchIssue1059Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        foreach (var db in _dbs)
        {
            (db as IDisposable)?.Dispose();
        }

        foreach (var path in _paths)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // Ignore cleanup errors.
            }
        }
    }

    /// <summary>
    /// Defect 1: the same upsert through <c>ExecuteSQL</c> and through <c>ExecuteBatchSQL</c> must store the same row.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_OnConflictDoUpdate_UpdatesTheExistingRow(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, note) VALUES ('a', 'initial')");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('a', 'upserted') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
        ]);

        Assert.Equal(["a|upserted"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 1, the mangling half: two fresh keys in one upsert batch used to store <c>new4') ON CONFLICT (id</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_OnConflictDoUpdate_TwoFreshKeys_StoreTheValuesUnmangled(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('d', 'new4') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
            "INSERT INTO t (id, note) VALUES ('e', 'new4') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
        ]);

        Assert.Equal(["d|new4", "e|new4"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 1: a batch where one key exists and one does not — the exact shape the issue listed as failing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_OnConflictDoUpdate_MixedExistingAndFreshKeys_AppliesBoth(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, note) VALUES ('a', 'initial')");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('a', 'batched') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
            "INSERT INTO t (id, note) VALUES ('b', 'batched') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
        ]);

        Assert.Equal(["a|batched", "b|batched"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 1's sibling: the same <c>LastIndexOf(')')</c> read also mangled a multi-row <c>INSERT … VALUES (…), (…)</c>
    /// inside a batch. Both tuples must land as rows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_MultiRowInsert_StoresEveryRow(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('a', 'one'), ('b', 'two')",
        ]);

        Assert.Equal(["a|one", "b|two"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 2: a batched DELETE followed by an INSERT of the same key must run in the caller's order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_DeleteThenInsertSameKey_AppliesInCallerOrder(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, note) VALUES ('a', 'original')");

        db.ExecuteBatchSQL(
        [
            "DELETE FROM t WHERE id = 'a'",
            "INSERT INTO t (id, note) VALUES ('a', 'deleted-then-inserted')",
        ]);

        Assert.Equal(["a|deleted-then-inserted"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 2, reverse order: an INSERT followed by a DELETE of the same key must leave the table without the row.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_InsertThenDeleteSameKey_AppliesInCallerOrder(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, note) VALUES ('a', 'original')");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('b', 'transient')",
            "DELETE FROM t WHERE id = 'b'",
        ]);

        Assert.Equal(["a|original"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 2: a mixed batch of a plain insert and an upsert keeps the caller's order too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_InsertThenUpsert_AppliesInCallerOrder(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, note TEXT)");

        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, note) VALUES ('a', 'first')",
            "INSERT INTO t (id, note) VALUES ('a', 'second') ON CONFLICT (id) DO UPDATE SET note = excluded.note",
        ]);

        Assert.Equal(["a|second"], Rows(db, "SELECT id, note FROM t ORDER BY id"));
    }

    /// <summary>
    /// Defect 3: a batch that REPLACEs a row whose nullable columns become <c>NULL</c> must terminate and store the
    /// replacement row. The second batch runs on a background thread with a watchdog so a hang fails this test
    /// instead of stalling the test host.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteBatchSQL_InsertOrReplace_RowWhoseNullableColumnsBecomeNull_TerminatesAndReplaces(bool singleFile)
    {
        var db = Open(singleFile);
        db.ExecuteSQL(
            "CREATE TABLE trip_energy (trip_id TEXT PRIMARY KEY, vin TEXT, started_utc TEXT, distance_km REAL, " +
            "energy_kwh REAL, kwh_per_100km REAL NULL, start_soc INTEGER NULL, end_soc INTEGER NULL, " +
            "method TEXT, updated_utc TEXT)");

        db.ExecuteBatchSQL(
        [
            "INSERT OR REPLACE INTO trip_energy (trip_id, vin, started_utc, distance_km, energy_kwh, kwh_per_100km, " +
            "start_soc, end_soc, method, updated_utc) VALUES ('t1', 'VIN1', '2026-01-01T00:00:00Z', 12.5, 2.5, " +
            "20.0, 80, 73, 'soc', '2026-01-01T00:01:00Z')",
        ]);

        RunWithWatchdog(
            () => db.ExecuteBatchSQL(
            [
                "INSERT OR REPLACE INTO trip_energy (trip_id, vin, started_utc, distance_km, energy_kwh, " +
                "kwh_per_100km, start_soc, end_soc, method, updated_utc) VALUES ('t1', 'VIN1', " +
                "'2026-01-01T00:00:00Z', 12.5, 2.5, 20.0, NULL, NULL, 'estimate', '2026-01-01T00:02:00Z')",
            ]),
            "ExecuteBatchSQL of INSERT OR REPLACE with NULL nullable columns");

        var rows = db.ExecuteQuery("SELECT trip_id, method, start_soc, end_soc FROM trip_energy");
        Assert.Single(rows);
        Assert.Equal("estimate", rows[0]["method"] as string);
        Assert.True(rows[0]["start_soc"] is null or DBNull, $"start_soc should be NULL, got '{rows[0]["start_soc"]}'");
        Assert.True(rows[0]["end_soc"] is null or DBNull, $"end_soc should be NULL, got '{rows[0]["end_soc"]}'");
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a background thread and fails the test when it does not finish within the
    /// watchdog window — a hang is reported as a test failure instead of stalling the test host.
    /// </summary>
    /// <param name="action">The work to run.</param>
    /// <param name="what">A description used in the failure message.</param>
    private static void RunWithWatchdog(Action action, string what)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20)))
        {
            Assert.Fail($"{what} did not return within 20 s (issue #1059 defect 3: hang).");
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>Opens a fresh database on the requested layout.</summary>
    /// <param name="singleFile">Whether to create a single-file <c>.scdb</c> database.</param>
    /// <returns>The database.</returns>
    private IDatabase Open(bool singleFile)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            singleFile ? $"SCDB_Issue1059_{Guid.NewGuid():N}.scdb" : $"SCDB_Issue1059_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = _factory.Create(path, "issue-1059-test-password");
        _dbs.Add(db);
        return db;
    }

    /// <summary>Runs a query and renders the rows as <c>value|value</c> strings.</summary>
    /// <param name="db">The database.</param>
    /// <param name="sql">The query.</param>
    /// <returns>One rendered string per row.</returns>
    private static string[] Rows(IDatabase db, string sql)
    {
        var rows = db.ExecuteQuery(sql);
        var result = new List<string>(rows.Count);
        foreach (var row in rows)
        {
            result.Add(string.Join('|', row.Values.Select(v => v is null or DBNull
                ? "NULL"
                : Convert.ToString(v, CultureInfo.InvariantCulture))));
        }

        return [.. result];
    }
}
