// <copyright file="MvccDatabaseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// The proof of the multi-writer database seam (phase 2b-2 slice 3 of requirement R-CW,
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>): a database opened with <see cref="ConcurrencyMode.MultiWriter"/> keeps
/// its tables as <see cref="MvccTable"/>s on its <see cref="IMvccStore"/>, so ordinary SQL — CREATE TABLE, INSERT,
/// SELECT, UPDATE, DELETE — runs on the MVCC store and survives a reopen, and a transaction opened on the store
/// isolates its writes until commit while a reader never waits for it (R2).
/// </summary>
public sealed class MvccDatabaseTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"scdb_mvcc_db_{Guid.NewGuid():N}");

    private Database Open(bool isReadOnly = false, ConcurrencyMode mode = ConcurrencyMode.MultiWriter, bool useGroupCommitWal = false) =>
        new(
            new ServiceCollection().AddSharpCoreDB().BuildServiceProvider(),
            _dbPath,
            "test_password",
            isReadOnly: isReadOnly,
            config: new DatabaseConfig { ConcurrencyMode = mode, UseGroupCommitWal = useGroupCommitWal });

    public void Dispose()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        try
        {
            if (Directory.Exists(_dbPath))
            {
                Directory.Delete(_dbPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // best effort
        }
        catch (UnauthorizedAccessException)
        {
            // best effort
        }
    }

    [Fact]
    public void SqlRunsOnTheMvccStore_CreateInsertSelectUpdateDelete()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a'), (2, 'b')");

        var rows = db.ExecuteQuery("SELECT id, v FROM items ORDER BY id");
        Assert.Equal(2, rows.Count);
        Assert.Equal("a", rows[0]["v"]);
        Assert.Equal("b", rows[1]["v"]);

        db.ExecuteSQL("UPDATE items SET v = 'z' WHERE id = 2");
        Assert.Equal("z", Assert.Single(db.ExecuteQuery("SELECT v FROM items WHERE id = 2"))["v"]);

        db.ExecuteSQL("DELETE FROM items WHERE id = 1");
        Assert.Equal("z", Assert.Single(db.ExecuteQuery("SELECT v FROM items"))["v"]);
    }

    [Fact]
    public void AReopenedMultiWriterDatabase_KeepsItsSchemaAndRows()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'kept')");
        }

        using var reopened = Open();
        Assert.Equal("kept", Assert.Single(reopened.ExecuteQuery("SELECT v FROM items"))["v"]);

        // The schema came back too: an INSERT without the column list works again.
        reopened.ExecuteSQL("INSERT INTO items VALUES (2, 'after-reopen')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT v FROM items").Count);
    }

    [Fact]
    public void ATransactionOnTheStore_IsolatesItsWrite_UntilCommit_AndTheReaderNeverWaits()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE jobs (id INTEGER PRIMARY KEY, state TEXT)");
        db.ExecuteSQL("INSERT INTO jobs (id, state) VALUES (1, 'open')");

        var store = ((IMultiWriterDatabase)db).MvccStore;
        using var transaction = store.Begin();
        using (MvccContext.Use(transaction))
        {
            db.ExecuteSQL("UPDATE jobs SET state = 'claimed' WHERE id = 1");
            Assert.Equal("claimed", Assert.Single(db.ExecuteQuery("SELECT state FROM jobs WHERE id = 1"))["state"]);
        }

        // The writer is still open: its write is not visible and the reader does not wait for it.
        Assert.Equal("open", Assert.Single(db.ExecuteQuery("SELECT state FROM jobs WHERE id = 1"))["state"]);

        transaction.Commit();
        Assert.Equal("claimed", Assert.Single(db.ExecuteQuery("SELECT state FROM jobs WHERE id = 1"))["state"]);
    }

    [Fact]
    public void TwoTransactionsOnDifferentRows_BothCommit_AndTheSameRowIsTheConflict()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE jobs (id INTEGER PRIMARY KEY, state TEXT)");
        db.ExecuteSQL("INSERT INTO jobs (id, state) VALUES (1, 'one'), (2, 'two')");

        var store = ((IMultiWriterDatabase)db).MvccStore;
        using var first = store.Begin();
        using var second = store.Begin();

        using (MvccContext.Use(first))
        {
            db.ExecuteSQL("UPDATE jobs SET state = 'first' WHERE id = 1");
        }

        using (MvccContext.Use(second))
        {
            db.ExecuteSQL("UPDATE jobs SET state = 'second' WHERE id = 2");
        }

        first.Commit();
        second.Commit();
        Assert.Equal("first", Assert.Single(db.ExecuteQuery("SELECT state FROM jobs WHERE id = 1"))["state"]);
        Assert.Equal("second", Assert.Single(db.ExecuteQuery("SELECT state FROM jobs WHERE id = 2"))["state"]);

        // The contested row: the second writer is refused the row by name, and nothing waits.
        using var holder = store.Begin();
        using (MvccContext.Use(holder))
        {
            db.ExecuteSQL("UPDATE jobs SET state = 'holder' WHERE id = 1");
        }

        using var challenger = store.Begin();
        using (MvccContext.Use(challenger))
        {
            var conflict = Assert.Throws<MvccWriteConflictException>(
                () => db.ExecuteSQL("UPDATE jobs SET state = 'challenger' WHERE id = 1"));
            Assert.Equal("jobs", conflict.Table);
            Assert.Equal("1", conflict.Key);
        }

        holder.Commit();
    }

    [Fact]
    public void AKeylessTable_IsRefused()
    {
        using var db = Open();
        Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("CREATE TABLE notes (body TEXT)"));
    }

    [Fact]
    public void ATableWithAUniqueConstraint_IsRefused()
    {
        using var db = Open();
        Assert.Throws<NotSupportedException>(
            () => db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, code TEXT UNIQUE)"));
    }

    [Fact]
    public void ASingleWriterDatabase_HasNoMvccStore()
    {
        using var db = Open(mode: ConcurrencyMode.SingleWriter);
        var mvcc = Assert.IsAssignableFrom<IMultiWriterDatabase>(db);
        Assert.Equal(ConcurrencyMode.SingleWriter, mvcc.ConcurrencyMode);
        Assert.Throws<InvalidOperationException>(() => mvcc.MvccStore);

        // ... and it is still the single-writer engine: SQL works as it always did.
        db.ExecuteSQL("CREATE TABLE plain (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO plain (id, v) VALUES (1, 'x')");
        Assert.Equal("x", Assert.Single(db.ExecuteQuery("SELECT v FROM plain"))["v"]);
    }

    [Fact]
    public void ASingleFileDatabase_RefusesTheMultiWriterMode()
    {
        var services = new ServiceCollection().AddSharpCoreDB().BuildServiceProvider();
        var provider = new Moq.Mock<SharpCoreDB.Storage.IStorageProvider>().Object;
        var error = Assert.Throws<NotSupportedException>(() =>
        {
            using var db = new Database(
                services,
                _dbPath,
                "test_password",
                isReadOnly: false,
                config: new DatabaseConfig { ConcurrencyMode = ConcurrencyMode.MultiWriter },
                storageProvider: provider);
        });
        Assert.Contains("directory layout", error.Message);
    }

    [Fact]
    public void CreateTable_LeavesNoRecordFile_AndDropRemovesTheRows()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a')");

        Assert.False(File.Exists(Path.Combine(_dbPath, "items.dat")));
        Assert.True(File.Exists(Path.Combine(_dbPath, Database.MvccLogFileName)));

        // The drop writes a durable drop record to the store and removes the rows: a new table of the same name — in
        // this session or after a reopen — never reads the dropped rows.
        db.ExecuteSQL("DROP TABLE items");
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
        Assert.Empty(db.ExecuteQuery("SELECT v FROM items"));
    }

    [Fact]
    public void ADroppedMultiWriterTable_DoesNotComeBackAfterAReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a')");
            db.ExecuteSQL("DROP TABLE items");
        }

        using var reopened = Open();
        reopened.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
        Assert.Empty(reopened.ExecuteQuery("SELECT v FROM items"));

        reopened.ExecuteSQL("INSERT INTO items (id, v) VALUES (2, 'b')");
        Assert.Equal("b", Assert.Single(reopened.ExecuteQuery("SELECT v FROM items"))["v"]);
    }

    [Fact]
    public void AReopenRoundTrip_KeepsTypesNullsAndEmptyValues()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE mixed (id INTEGER PRIMARY KEY, s TEXT, n REAL, b BOOLEAN)");
            db.ExecuteSQL("INSERT INTO mixed (id, s, n, b) VALUES (1, 'text', 1.5, 1)");
            db.ExecuteSQL("INSERT INTO mixed (id, s, n, b) VALUES (2, '', NULL, 0)");
        }

        using var reopened = Open();
        var rows = reopened.ExecuteQuery("SELECT id, s, n, b FROM mixed ORDER BY id");
        Assert.Equal(2, rows.Count);
        Assert.Equal("text", rows[0]["s"]);
        Assert.Equal(1.5, Convert.ToDouble(rows[0]["n"]));
        Assert.Equal(string.Empty, rows[1]["s"]);
        Assert.True(rows[1]["n"] is null or DBNull, "a NULL column comes back as NULL, not as an empty string");
    }

    [Fact]
    public void CreateIndex_OnAMultiWriterTable_ServesLookups_AndSurvivesAReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a'), (2, 'b'), (3, 'a')");
            db.ExecuteSQL("CREATE INDEX ix_items_v ON items (v)");

            Assert.Equal(2, db.FindByIndex("items", "v", "a").Count);
            var listed = db.ExecuteQuery(
                "SELECT index_name, column_name FROM information_schema.indexes WHERE table_name = 'items'");
            Assert.Contains(listed, row => Convert.ToString(row["index_name"]) == "ix_items_v");
        }

        // The definition travels in the descriptor; the map is rebuilt from the store's rows on the first lookup.
        using var reopened = Open();
        Assert.Equal(2, reopened.FindByIndex("items", "v", "a").Count);
        var afterReopen = reopened.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE table_name = 'items'");
        Assert.Contains(afterReopen, row => Convert.ToString(row["index_name"]) == "ix_items_v");
    }

    [Fact]
    public void AMultiWriterDatabase_DoesNotOpenTheEngineWal_ItsOwnLogIsTheWal()
    {
        using (var db = Open(useGroupCommitWal: true))
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a')");

            var files = Directory.GetFiles(_dbPath).Select(Path.GetFileName).ToArray();
            Assert.Contains(Database.MvccLogFileName, files);
            // No wal-<instance>.log beside it: the store's log carries the transactions and their commit LSNs, and
            // nothing would replay a second WAL.
            Assert.DoesNotContain(files, name => name!.StartsWith("wal-", StringComparison.OrdinalIgnoreCase));
        }

        using var reopened = Open(useGroupCommitWal: true);
        Assert.Equal("a", Assert.Single(reopened.ExecuteQuery("SELECT v FROM items"))["v"]);
    }

    [Fact]
    public void AUniqueIndex_OnAMultiWriterTable_IsRefused()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'a')");

        // Only the primary key is an enforced key on the store today: a UNIQUE index is refused, never silently flat.
        var error = Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("CREATE UNIQUE INDEX ix_items_v ON items (v)"));
        Assert.Contains("UNIQUE", error.Message);

        var listed = db.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'items'");
        Assert.DoesNotContain(listed, row => Convert.ToString(row["index_name"]) == "ix_items_v");
    }

    [Fact]
    public void AnUpdateWithAComputedSetExpression_RunsOnTheStore()
    {
        // Issue #917, the reporter's real-server gap: `UPDATE t SET n = n + 1 WHERE id = 1` was refused on a
        // multi-writer table ("MvccTable does not support an UPDATE whose SET value is an expression"); the same
        // message appeared for the WITH … UPDATE … FROM rewrite, which produces a computed SET as well.
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE counters (id INTEGER PRIMARY KEY, n INTEGER)");
        db.ExecuteSQL("INSERT INTO counters (id, n) VALUES (1, 0), (2, 10)");

        db.ExecuteSQL("UPDATE counters SET n = n + 1 WHERE id = 1");
        db.ExecuteSQL("UPDATE counters SET n = n + 1");
        db.ExecuteSQL("UPDATE counters SET n = n * 2 WHERE id = 2");

        var rows = db.ExecuteQuery("SELECT id, n FROM counters ORDER BY id");
        Assert.Equal(2, Convert.ToInt64(rows[0]["n"], System.Globalization.CultureInfo.InvariantCulture));
        // 10 → +1 (all rows) → 11 → ×2 → 22.
        Assert.Equal(22, Convert.ToInt64(rows[1]["n"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ADeleteThroughASubquery_RunsOnTheStore()
    {
        // Issue #917, the reporter's real-server gap: `DELETE … WHERE id IN (SELECT …)` reached the interface's
        // default (a row predicate) and threw on a multi-writer table.
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE jobs (id INTEGER PRIMARY KEY, state TEXT)");
        db.ExecuteSQL("INSERT INTO jobs (id, state) VALUES (1, 'done'), (2, 'pending'), (3, 'done')");

        var deleted = db.ExecuteQuery("DELETE FROM jobs WHERE id IN (SELECT id FROM jobs WHERE state = 'done') RETURNING id");

        Assert.Equal(2, deleted.Count);
        var left = db.ExecuteQuery("SELECT id FROM jobs");
        Assert.Equal(2L, Convert.ToInt64(Assert.Single(left)["id"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void AWithUpdateFrom_RunsOnTheStore()
    {
        // Issue #917, the reporter's real-server gap: the WITH … UPDATE … FROM rewrite turns the FROM into a computed
        // SET, so it failed with the expression message on a multi-writer table.
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE jobs (id INTEGER PRIMARY KEY, state TEXT)");
        db.ExecuteSQL("INSERT INTO jobs (id, state) VALUES (1, 'pending'), (2, 'pending'), (3, 'pending')");

        var updated = db.ExecuteQuery(
            "WITH due AS (SELECT id FROM jobs WHERE state = 'pending' ORDER BY id LIMIT 2) " +
            "UPDATE jobs SET state = 'claimed' FROM due WHERE jobs.id = due.id RETURNING jobs.id");

        Assert.Equal(2, updated.Count);
        var claimed = db.ExecuteQuery("SELECT id FROM jobs WHERE state = 'claimed' ORDER BY id");
        Assert.Equal([1L, 2L], claimed.Select(row => Convert.ToInt64(row["id"], System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void AMultiWriterDatabase_RecordsItsLayout_AndASingleWriterOpenOfItIsRefused()
    {
        // Requirement R-CW, phase 4 readiness (docs/storage/MVCC_ENGINE_DESIGN.md §6): the mode is a config choice, so
        // a single-writer open of a multi-writer directory used to load the table descriptors, find no record files
        // (a multi-writer table has none) and report an empty database — a silent "no data". The layout marker and
        // the store's log turn that into a refusal that names the mode.
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'kept')");
        }

        Assert.True(
            File.Exists(Path.Combine(_dbPath, Database.MvccLayoutMarkerFileName)),
            "a multi-writer database must record its layout in its directory");

        var refused = Assert.Throws<InvalidOperationException>(() => Open(mode: ConcurrencyMode.SingleWriter));
        Assert.Contains("MultiWriter", refused.Message, StringComparison.Ordinal);

        // The refusal did not cost the data: opened the way its layout says, the row is there.
        using var reopened = Open();
        Assert.Equal("kept", Convert.ToString(reopened.ExecuteQuery("SELECT v FROM items WHERE id = 1")[0]["v"]));
    }

    [Fact]
    public void ADirectoryWithTheMvccLogOnly_IsRefusedAsSingleWriterToo()
    {
        // A directory from before the marker: the store's log alone says the rows are in the MVCC store.
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'kept')");
        }

        File.Delete(Path.Combine(_dbPath, Database.MvccLayoutMarkerFileName));

        var refused = Assert.Throws<InvalidOperationException>(() => Open(mode: ConcurrencyMode.SingleWriter));
        Assert.Contains(Database.MvccLogFileName, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASingleWriterDatabase_IsNotRefused_AndGetsNoLayoutMarker()
    {
        using (var db = Open(mode: ConcurrencyMode.SingleWriter))
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO items (id, v) VALUES (1, 'kept')");
        }

        Assert.False(File.Exists(Path.Combine(_dbPath, Database.MvccLayoutMarkerFileName)));

        // Reopened as the default (SingleWriter, no marker present) — the ordinary path is untouched.
        using var reopened = Open(mode: ConcurrencyMode.SingleWriter);
        Assert.Equal("kept", Convert.ToString(reopened.ExecuteQuery("SELECT v FROM items WHERE id = 1")[0]["v"]));
    }

    [Fact]
    public void AMultiWriterOpen_OfASingleWriterDirectory_IsRefused_AndLeavesTheDatabaseIntact()
    {
        // Issue #926: the guard ran one way only. Opening an existing single-writer directory as MultiWriter showed it
        // empty and — on dispose — rewrote the descriptors without their data file (an MvccTable descriptor carries
        // none), so the database no longer opened as SingleWriter either. The refusal now comes before the marker and
        // before Load/SaveMetadata, and the directory is untouched.
        using (var single = Open(mode: ConcurrencyMode.SingleWriter))
        {
            single.ExecuteSQL("CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
            single.ExecuteSQL("INSERT INTO acc (id, n) VALUES (1, 100)");
        }

        var refused = Assert.Throws<InvalidOperationException>(() => Open(mode: ConcurrencyMode.MultiWriter));
        Assert.Contains("MultiWriter", refused.Message, StringComparison.Ordinal);
        Assert.Contains("acc.dat", refused.Message, StringComparison.OrdinalIgnoreCase);

        // Nothing was written: no marker, and the single-writer database still opens with its row.
        Assert.False(File.Exists(Path.Combine(_dbPath, Database.MvccLayoutMarkerFileName)));
        using var reopened = Open(mode: ConcurrencyMode.SingleWriter);
        Assert.Equal(100, Convert.ToInt64(reopened.ExecuteQuery("SELECT n FROM acc WHERE id = 1")[0]["n"]));
    }
}
