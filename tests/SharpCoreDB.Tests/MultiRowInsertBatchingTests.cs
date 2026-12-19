// <copyright file="MultiRowInsertBatchingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

/// <summary>
/// The multi-row <c>INSERT … VALUES (…), (…)</c> batched lowering (plan §5, item 1).
/// <para>
/// The statement used to lower to one <see cref="Table.Insert"/> call per row — one standalone
/// write-through append each — and now routes to <see cref="Table.InsertBatch"/> when nothing needs
/// per-row semantics. These tests pin both halves of that contract: that the gate rejects exactly the
/// tables where the batch core does not implement the per-row behaviour (CHECK constraints, unique
/// secondary indexes), and that the batched path lands every row correctly — count, values, RETURNING and
/// <c>last_insert_rowid</c>.
/// </para>
/// <para>
/// Trigger gating (<c>SqlParser.HasTriggersFor</c>) is pinned here too: a trigger belongs to its own database's
/// parser (issue #785), so an <c>INSERT</c> trigger registered on this test's table keeps the batched core off and
/// fires per row without touching any other test in the run.
/// </para>
/// </summary>
public sealed class MultiRowInsertBatchingTests : IDisposable
{
    /// <summary>
    /// Rows per statement the tests use to exercise the batched path — comfortably above the parser's floor,
    /// which is **2** (see the measurements recorded in <c>SqlParser.DML.ExecuteInsert</c>: batching wins from
    /// the smallest multi-row statement upward, because it removes one write-through table append per row
    /// against one transaction per statement).
    /// <para>
    /// Deliberately small. These tests only need to exceed the floor to take the batched path, and this suite
    /// runs collections in parallel: the earlier value of 1,200 was sized for a 1,000-row floor that no longer
    /// exists, and it made every one of these tests perform seconds of heavy I/O alongside timing-sensitive
    /// tests elsewhere in the suite.
    /// </para>
    /// </summary>
    private const int BatchedShapeRows = 20;

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public MultiRowInsertBatchingTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var provider = services.BuildServiceProvider();
        _factory = provider.GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_MultiRowInsert_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dirPath);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private string NewDir(string name)
    {
        var dir = Path.Combine(_dirPath, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private IDatabase Open(string dir) =>
        _factory.Create(dir, "pw", isReadOnly: false, new DatabaseConfig { NoEncryptMode = true });

    private Table TableOf(IDatabase db)
    {
        Assert.True(db.TryGetTable("t", out var t));
        return Assert.IsType<Table>(t);
    }

    /// <summary>One <c>INSERT … VALUES</c> statement carrying <paramref name="rows"/> tuples.</summary>
    private static string MultiRowInsert(int rows, int firstId = 1)
    {
        var sb = new StringBuilder(rows * 24);
        sb.Append("INSERT INTO t (id, name, score) VALUES ");

        for (int i = 0; i < rows; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            int id = firstId + i;
            sb.Append('(').Append(id.ToString(CultureInfo.InvariantCulture))
              .Append(", 'user").Append(id.ToString(CultureInfo.InvariantCulture))
              .Append("', ").Append((id % 100).ToString(CultureInfo.InvariantCulture)).Append(')');
        }

        return sb.ToString();
    }

    private static long CountOf(IDatabase db) =>
        Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) AS n FROM t")[0].Values.First(), CultureInfo.InvariantCulture);

    // ── The gate ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void CanUseBatchedInsert_IsTrue_ForPlainTableWithNonUniqueIndex()
    {
        var db = Open(NewDir("gate_plain"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");
        db.ExecuteSQL("CREATE INDEX idx_t_name ON t(name)"); // non-unique: the batch core need not enforce it

        Assert.True(TableOf(db).CanUseBatchedInsert);
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void CanUseBatchedInsert_IsFalse_WithCheckConstraint()
    {
        var db = Open(NewDir("gate_check"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER CHECK (score < 1000))");

        // The batch core does not evaluate CHECK constraints, so the per-row loop must be kept — otherwise
        // the fast path would start accepting rows the per-row path rejects.
        Assert.False(TableOf(db).CanUseBatchedInsert);
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void CanUseBatchedInsert_IsTrue_WithUniqueSecondaryIndex_BecauseTheBatchCoreEnforcesIt()
    {
        // Up to 2.1.4 a unique secondary index forced the per-row loop, because the batch core did not enforce it. The
        // batch core now validates unique indexes (Table.UniqueKeys), so the batched path stays on — and still rejects a
        // duplicate, keeping none of the statement's rows.
        var db = Open(NewDir("gate_unique"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");
        TableOf(db).CreateHashIndex("idx_t_name_unique", "name", isUnique: true);
        db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES (1, 'a', 1)");

        Assert.True(TableOf(db).CanUseBatchedInsert);
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES (2, 'b', 2), (3, 'a', 3)"));
        Assert.Single(db.ExecuteQuery("SELECT id FROM t"));
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void MultiRowInsert_WithInsertTrigger_TakesThePerRowLoopAndFiresPerRow()
    {
        // The batch core does not fire triggers, so a table with one keeps the per-row loop — where the AFTER INSERT
        // trigger runs once per row. The trigger belongs to this database only (issue #785).
        var db = Open(NewDir("gate_trigger"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");
        db.ExecuteSQL("CREATE TABLE audit (id INTEGER, name TEXT)");
        db.ExecuteSQL("CREATE TRIGGER trg_after_insert AFTER INSERT ON t BEGIN INSERT INTO audit VALUES (NEW.id, NEW.name) END");

        db.ExecuteSQL(MultiRowInsert(3));

        Assert.Equal(3, CountOf(db));
        Assert.Equal(3, Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) AS n FROM audit")[0].Values.First(), CultureInfo.InvariantCulture));
        (db as IDisposable)?.Dispose();
    }

    // ── The batched path ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BatchedMultiRowInsert_LandsEveryRowAndIsQueryable()
    {
        var db = Open(NewDir("batched_rows"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");
        db.ExecuteSQL("CREATE INDEX idx_t_name ON t(name)");

        int rows = BatchedShapeRows + 200;
        db.ExecuteSQL(MultiRowInsert(rows));

        Assert.Equal(rows, CountOf(db));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = 1"));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = " + rows.ToString(CultureInfo.InvariantCulture)));
        Assert.Empty(db.ExecuteQuery("SELECT * FROM t WHERE id = " + (rows + 1).ToString(CultureInfo.InvariantCulture)));
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void BatchedMultiRowInsert_SurvivesReopen()
    {
        var dir = NewDir("batched_reopen");
        int rows = BatchedShapeRows + 100;

        var db = Open(dir);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");
        db.ExecuteSQL(MultiRowInsert(rows));
        (db as IDisposable)?.Dispose();

        var reopened = Open(dir);
        Assert.Equal(rows, CountOf(reopened));
        Assert.Single(reopened.ExecuteQuery("SELECT * FROM t WHERE id = " + rows.ToString(CultureInfo.InvariantCulture)));
        (reopened as IDisposable)?.Dispose();
    }

    [Fact]
    public void BatchedMultiRowInsert_Returning_ReturnsEveryRow()
    {
        var db = Open(NewDir("batched_returning"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        int rows = BatchedShapeRows + 50;
        var returned = db.ExecuteQuery(MultiRowInsert(rows) + " RETURNING id, name");

        Assert.Equal(rows, returned.Count);
        Assert.Equal(rows, CountOf(db));
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void BatchedMultiRowInsert_SetsLastInsertRowIdFromPrimaryKey()
    {
        var db = Open(NewDir("batched_rowid"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        int rows = BatchedShapeRows + 7;
        db.ExecuteSQL(MultiRowInsert(rows, firstId: 5000));

        // The batch core records the last storage POSITION with the database; the parser re-points it at the
        // primary key, exactly as a loop of per-row Insert calls would have left it.
        Assert.Equal(5000 + rows - 1, db.GetLastInsertRowId());
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void BatchedMultiRowInsert_RejectsDuplicatePrimaryKeyWithinOneStatement()
    {
        var db = Open(NewDir("batched_duppk"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        var statement = MultiRowInsert(BatchedShapeRows) + ", (1, 'dup', 1)";
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL(statement));
        (db as IDisposable)?.Dispose();
    }

    // ── The gate protecting semantics ───────────────────────────────────────────────────────────

    [Fact]
    public void MultiRowInsert_WithCheckConstraint_StillRejectsViolations_AtBatchedSizes()
    {
        var db = Open(NewDir("check_enforced"));
        // The bound is low on purpose: the statement has to *contain* a violating row whatever size the
        // helper generates (scores are `id % 100`), otherwise this test would pass for the wrong reason.
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER CHECK (score < 5))");
        Assert.False(TableOf(db).CanUseBatchedInsert);

        // A statement at the batched-path size, carrying several violating rows. The gate keeps the per-row
        // loop, so the CHECK constraint must still throw — the guarantee the row-count floor must not erode.
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL(MultiRowInsert(BatchedShapeRows + 10)));
        (db as IDisposable)?.Dispose();
    }

    // ── The VALUES scanner ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void MultiRowInsert_ParsesParensAndCommasInsideStringLiterals()
    {
        var db = Open(NewDir("scanner_strings"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        // A tuple's closing paren is found by depth, ignoring parens inside quoted strings, and commas
        // inside those strings stay part of the value. The scanner was rewritten to walk the statement
        // once instead of re-slicing the remainder per tuple, so this is the case that pins it.
        db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES (1, 'a,b)', 1), (2, 'c(d,e', 2)");

        Assert.Equal(2L, CountOf(db));
        Assert.Contains("a,b)", db.ExecuteQuery("SELECT name FROM t WHERE id = 1")[0].Values);
        Assert.Contains("c(d,e", db.ExecuteQuery("SELECT name FROM t WHERE id = 2")[0].Values);
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void MultiRowInsert_ToleratesWhitespaceAndNewlinesBetweenTuples()
    {
        var db = Open(NewDir("scanner_whitespace"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        // No space after VALUES, several spaces after a separator comma, and a newline as a separator: all
        // of which the previous implementation absorbed with Trim() and the rewrite has to keep absorbing.
        db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES(1, 'a', 1),  (2, 'b', 2),\n(3, 'c', 3)");

        Assert.Equal(3L, CountOf(db));
        (db as IDisposable)?.Dispose();
    }

    [Fact]
    public void MultiRowInsert_TrailingSeparator_StopsWithoutThrowing()
    {
        var db = Open(NewDir("scanner_trailing"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        // A trailing comma with no tuple after it ended the scan before this change and still does: the
        // rewrite is deliberately no MORE permissive, so malformed input is not silently accepted.
        db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES (1, 'a', 1),");

        Assert.Equal(1L, CountOf(db));
        (db as IDisposable)?.Dispose();
    }

    // ── The floor ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void MultiRowInsert_FromTwoRowsUp_IsAtomicOnFailure()
    {
        var db = Open(NewDir("floor_two"));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score INTEGER)");

        // Which path ran is observable through atomicity, without touching any global state (the profiler is
        // process-wide and another test class asserts on it): the batched core validates every row before
        // writing any, so a statement whose *second* row violates the primary key inserts NOTHING, whereas the
        // per-row loop would have left row 1 behind. The parser's floor is 2, so a two-row statement must take
        // the batched path — this test fails if the floor is ever raised again, which is exactly the mistake
        // it was written to prevent.
        Assert.ThrowsAny<Exception>(() =>
            db.ExecuteSQL("INSERT INTO t (id, name, score) VALUES (1, 'a', 1), (1, 'b', 2)"));

        Assert.Equal(0L, CountOf(db));
        (db as IDisposable)?.Dispose();
    }
}
