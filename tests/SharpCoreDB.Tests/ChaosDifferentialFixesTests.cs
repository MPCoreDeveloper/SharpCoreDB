// <copyright file="ChaosDifferentialFixesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Regressions for the chaos/differential findings #1274-#1286. Each fixed finding notes its issue number; the
/// deliberate multi-dialect / permissive WONTFIX findings (#1281-#1284) are recorded in the issue tracker.
/// Issue #1287 is handled by its dedicated process and deliberately not part of this suite.
/// </summary>
public sealed class ChaosDifferentialFixesTests : IDisposable
{
    private const string Password = "chaos-test-password";
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public ChaosDifferentialFixesTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Chaos_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string PathFor(string name, bool singleFile) =>
        Path.Combine(_root, singleFile ? name + ".scdb" : name);

    private static DatabaseConfig Config(bool encrypted = false) => new()
    {
        NoEncryptMode = !encrypted,
    };

    private IDatabase Open(string path, DatabaseConfig? config = null) =>
        _factory.Create(path, Password, isReadOnly: false, config: config ?? Config(), securityConfig: SecurityConfig.Default);

    // #1274: DisposeAsync with an open transaction rolls back uncommitted rows on single-file layout.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_WithOpenTransaction_RollsBackUncommittedRows(bool encrypted)
    {
        var path = PathFor($"dispose_{encrypted}", singleFile: true);
        var config = Config(encrypted);

        var db = Open(path, config);
        db.ExecuteSQL("CREATE TABLE tx (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("CREATE INDEX idx_tx_v ON tx(v)");
        db.ExecuteSQL("INSERT INTO tx VALUES (1, 'committed')");
        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("INSERT INTO tx VALUES (2, 'uncommitted-a')");
        db.ExecuteSQL("INSERT INTO tx VALUES (3, 'uncommitted-b')");
        await db.DisposeAsync();

        await using var reopened = Open(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, v FROM tx ORDER BY id");
        var row = Assert.Single(rows);
        Assert.Equal(1, Convert.ToInt32(row["id"]));
        Assert.Equal("committed", Convert.ToString(row["v"]));
        Assert.Empty(reopened.FindByIndex("tx", "v", "uncommitted-a"));
        Assert.Single(reopened.FindByIndex("tx", "v", "committed"));
    }

    // #1275: a select-list alias named oid is an alias, not the rowid pseudo-column, in a JOIN.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectAliasOid_InJoin_ReturnsRows(bool singleFile)
    {
        var path = PathFor($"alias_{singleFile}", singleFile);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE a (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("CREATE TABLE b (id INTEGER PRIMARY KEY, a_id INTEGER)");
        db.ExecuteSQL("INSERT INTO a VALUES (1, 'x'), (2, 'y')");
        db.ExecuteSQL("INSERT INTO b VALUES (10, 1), (11, 2)");

        var rows = db.ExecuteQuery("SELECT a.id AS oid, b.id AS bid FROM a LEFT JOIN b ON b.a_id = a.id ORDER BY a.id");
        Assert.Equal(2, rows.Count);
        Assert.Equal([1, 2], rows.Select(row => Convert.ToInt32(row["oid"])).ToArray());
        Assert.Equal([10, 11], rows.Select(row => Convert.ToInt32(row["bid"])).ToArray());

        var otherAlias = db.ExecuteQuery("SELECT a.id AS row_alias, b.id AS bid FROM a LEFT JOIN b ON b.a_id = a.id ORDER BY a.id");
        Assert.Equal(2, otherAlias.Count);
        Assert.Equal([1, 2], otherAlias.Select(row => Convert.ToInt32(row["row_alias"])).ToArray());

        var implicitAlias = db.ExecuteQuery("SELECT a.id oid, b.id bid FROM a LEFT JOIN b ON b.a_id = a.id ORDER BY a.id");
        Assert.Equal(2, implicitAlias.Count);
        Assert.Equal([1, 2], implicitAlias.Select(row => Convert.ToInt32(row["oid"])).ToArray());
        Assert.Equal([10, 11], implicitAlias.Select(row => Convert.ToInt32(row["bid"])).ToArray());
    }

    // #1276: SQL-standard doubled double-quotes inside quoted table/column identifiers. Single-file storage
    // names blocks in the catalog, so it can carry a quoted table name for which directory mode's filesystem
    // safety rule (TableNameRules) forbids a `.dat` file name.
    [Fact]
    public async Task DoubledQuotes_InQuotedIdentifiers_CreateInsertAndSelect()
    {
        var path = PathFor("dquote", singleFile: true);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE \"weird\"\"name\" (\"col\"\"q\" INTEGER, \"a b\" TEXT)");
        db.ExecuteSQL("INSERT INTO \"weird\"\"name\" (\"col\"\"q\", \"a b\") VALUES (1, 'v')");

        var rows = db.ExecuteQuery("SELECT \"col\"\"q\" AS cq, \"a b\" AS ab FROM \"weird\"\"name\"");
        var row = Assert.Single(rows);
        Assert.Equal(1, Convert.ToInt32(row["cq"]));
        Assert.Equal("v", Convert.ToString(row["ab"]));
    }

    // #1277: quoted keywords/spaces in identifiers must work in SELECT, WHERE, ORDER BY and GROUP BY.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuotedKeywordIdentifiers_SelectWhereOrderAndGroupBy(bool singleFile)
    {
        var path = PathFor($"keywords_{singleFile}", singleFile);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE \"order table\" (\"select\" INTEGER, \"order by\" TEXT, \"group by\" TEXT, \"my col\" TEXT)");
        db.ExecuteSQL("INSERT INTO \"order table\" (\"select\", \"order by\", \"group by\", \"my col\") VALUES (1, 'a', 'g', 'x'), (2, 'b', 'g', 'y'), (3, 'a', 'h', 'z')");

        var filtered = db.ExecuteQuery("SELECT \"select\" AS s, \"order by\" AS ob FROM \"order table\" WHERE \"order by\" = 'a' ORDER BY \"select\" DESC");
        Assert.Equal(2, filtered.Count);
        Assert.Equal([3, 1], filtered.Select(row => Convert.ToInt32(row["s"])).ToArray());
        Assert.All(filtered, row => Assert.Equal("a", Convert.ToString(row["ob"])));

        var grouped = db.ExecuteQuery("SELECT \"order by\" AS ob, COUNT(*) AS c FROM \"order table\" GROUP BY \"order by\" ORDER BY \"order by\"");
        Assert.Equal(2, grouped.Count);
        Assert.Equal("a", Convert.ToString(grouped[0]["ob"]));
        Assert.Equal(2L, Convert.ToInt64(grouped[0]["c"]));
        Assert.Equal("b", Convert.ToString(grouped[1]["ob"]));
        Assert.Equal(1L, Convert.ToInt64(grouped[1]["c"]));
    }

    // #1278: quoted identifiers with leading/trailing whitespace keep their exact spelling. Directory mode
    // intentionally cannot map a trailing space to a portable file name, so this is the single-file surface.
    [Fact]
    public async Task WhitespacePaddedQuotedIdentifiers_CreateInsertSelectAndCount()
    {
        var path = PathFor("spaced", singleFile: true);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE \"  spaced  \" (\"  col  \" INTEGER, \"normal\" TEXT)");
        db.ExecuteSQL("INSERT INTO \"  spaced  \" (\"  col  \", \"normal\") VALUES (5, 'ok')");

        var all = db.ExecuteQuery("SELECT * FROM \"  spaced  \"");
        var allRow = Assert.Single(all);
        Assert.Equal(5, Convert.ToInt32(allRow.Values.First()));

        var rows = db.ExecuteQuery("SELECT \"  col  \" AS c, \"normal\" AS n FROM \"  spaced  \"");
        var row = Assert.Single(rows);
        Assert.Equal(5, Convert.ToInt32(row["c"]));
        Assert.Equal("ok", Convert.ToString(row["n"]));

        var counted = db.ExecuteQuery("SELECT COUNT(*) AS c FROM \"  spaced  \" WHERE \"  col  \" = 5");
        Assert.Equal(1L, Convert.ToInt64(Assert.Single(counted)["c"]));
    }

    // #1279: FindByIndex agrees with SQL after CREATE INDEX and explicit CreateHashIndex on both layouts,
    // and stays in sync across UPDATE, DELETE, ROLLBACK and reopen.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FindByIndex_MatchesSqlAfterUpdateDeleteAndRollback(bool singleFile, bool explicitHashIndex)
    {
        var path = PathFor($"findbyindex_{singleFile}_{explicitHashIndex}", singleFile);
        await using (var db = Open(path))
        {
            db.ExecuteSQL("CREATE TABLE fi (id INTEGER PRIMARY KEY, v INTEGER, s TEXT)");
            if (explicitHashIndex)
            {
                Assert.True(db.TryGetTable("fi", out var table));
                table!.CreateHashIndex("v");
            }
            else
            {
                db.ExecuteSQL("CREATE INDEX fi_v ON fi(v)");
            }

            db.ExecuteSQL("INSERT INTO fi VALUES (1, 10, 'a'), (2, 20, 'b'), (3, 10, 'c')");

            var viaApi = db.FindByIndex("fi", "v", 10);
            Assert.Equal(2, viaApi.Count);
            if (explicitHashIndex)
            {
                Assert.True(db.TryGetTable("fi", out var indexedTable));
                Assert.True(indexedTable!.HasHashIndex("v"));
                Assert.NotNull(indexedTable.GetHashIndexStatistics("v"));
            }
            Assert.Equal([1, 3], viaApi.Select(row => Convert.ToInt32(row["id"])).OrderBy(id => id).ToArray());

            db.ExecuteSQL("UPDATE fi SET v = 99 WHERE id = 1");
            db.ExecuteSQL("DELETE FROM fi WHERE id = 3");
            Assert.Empty(db.FindByIndex("fi", "v", 10));
            var at99 = Assert.Single(db.FindByIndex("fi", "v", 99));
            Assert.Equal(1, Convert.ToInt32(at99["id"]));
            var pk = db.FindByPrimaryKey("fi", 1);
            Assert.NotNull(pk);
            Assert.Equal(99, Convert.ToInt32(pk!["v"]));

            db.ExecuteSQL("BEGIN");
            db.ExecuteSQL("INSERT INTO fi VALUES (4, 10, 'd')");
            db.ExecuteSQL("ROLLBACK");
            Assert.Empty(db.FindByIndex("fi", "v", 10));
        }

        await using var reopened = Open(path);
        Assert.Empty(reopened.FindByIndex("fi", "v", 10));
        if (explicitHashIndex)
        {
            // Explicit CreateHashIndex is an in-memory registration per handle on both layouts; after reopen the
            // persisted row state is still correct through SQL and the primary-key API.
            var viaSql = reopened.ExecuteQuery("SELECT id FROM fi WHERE v = 99 ORDER BY id");
            Assert.Equal(1, Convert.ToInt32(Assert.Single(viaSql)["id"]));
        }
        else
        {
            var reopened99 = Assert.Single(reopened.FindByIndex("fi", "v", 99));
            Assert.Equal(1, Convert.ToInt32(reopened99["id"]));
        }
    }

    // #1280: GetLastInsertRowId returns the explicit primary-key rowid on both layouts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetLastInsertRowId_AfterExplicitPkInserts_ReturnsId(bool singleFile)
    {
        var path = PathFor($"lastid_{singleFile}", singleFile);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE idt (id INTEGER PRIMARY KEY, v TEXT)");

        db.ExecuteSQL("INSERT INTO idt (id, v) VALUES (1, 'a')");
        Assert.Equal(1, db.GetLastInsertRowId());
        db.ExecuteSQL("INSERT INTO idt (id, v) VALUES (42, 'b')");
        Assert.Equal(42, db.GetLastInsertRowId());
        db.ExecuteSQL("INSERT INTO idt (id, v) VALUES (7, 'c')");
        Assert.Equal(7, db.GetLastInsertRowId());
    }

    // #1285: COMMIT/ROLLBACK without an active transaction mention the missing transaction, not batch update.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAndRollback_WithoutTransaction_ReportMissingTransaction(bool singleFile)
    {
        var path = PathFor($"txerror_{singleFile}", singleFile);
        await using var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");

        var commit = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("COMMIT"));
        Assert.Contains("cannot commit - no transaction is active", commit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("batch update", commit.Message, StringComparison.OrdinalIgnoreCase);

        var rollback = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ROLLBACK"));
        Assert.Contains("cannot rollback - no transaction is active", rollback.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("batch update", rollback.Message, StringComparison.OrdinalIgnoreCase);
    }

    // #1286: abrupt DisposeAsync during a write loop surfaces clean disposal/cancellation and reopen stays whole.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbruptDisposeAsync_DuringWriteLoop_DoesNotLeakChannelClosedException(bool encrypted)
    {
        var path = PathFor($"abrupt_{encrypted}", singleFile: true);
        var config = Config(encrypted);
        var db = Open(path, config);
        db.ExecuteSQL("CREATE TABLE ab (id INTEGER PRIMARY KEY, grp INTEGER, val TEXT)");

        var errors = new ConcurrentQueue<Exception>();
        var started = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            try
            {
                for (var i = 1; i <= 250; i++)
                {
                    db.ExecuteSQL($"INSERT INTO ab VALUES ({i}, {i % 10}, 'ins-{i}-{new string('x', 256)}')");
                    if (i == 5)
                    {
                        started.Set();
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        });
        writer.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)), "writer did not start");
        await db.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(writer.Join(TimeSpan.FromSeconds(20)), "writer did not stop after disposal");

        Assert.DoesNotContain(errors, ex => ex is System.Threading.Channels.ChannelClosedException);
        foreach (var ex in errors)
        {
            Assert.True(
                ex is ObjectDisposedException or OperationCanceledException,
                $"unexpected writer exception after disposal: {ex.GetType().FullName}: {ex.Message}");
        }

        await using var reopened = Open(path, config);
        var rows = reopened.ExecuteQuery("SELECT id, grp, LENGTH(val) AS len FROM ab ORDER BY id");
        Assert.All(rows, row =>
        {
            Assert.InRange(Convert.ToInt32(row["grp"]), 0, 9);
            Assert.True(Convert.ToInt32(row["len"]) > 0);
        });
    }
}

