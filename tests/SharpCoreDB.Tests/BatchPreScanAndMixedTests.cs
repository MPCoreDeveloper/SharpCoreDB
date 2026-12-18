// <copyright file="BatchPreScanAndMixedTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The batch dispatchers' leading-verb pre-scan and the early stop of the mixed-batch classification
/// (session 130, Lever C).
/// <para>
/// Both dispatchers now compute the SELECT route and the schema-change verdict in one span pass before
/// classification, instead of one <c>Any</c> per concern — the schema test used to re-trim every statement of a
/// canonical UPDATE batch after it had already run. And the classifier behind
/// <see cref="Database.ExecuteBatchSQL"/> stops at the second statement kind of a mixed batch: two kinds already
/// make the batch non-homogeneous, so the grouped executor is off the table and the remaining statements are never
/// classified (their buckets would be discarded with the rest). These tests pin that the saved work changed
/// nothing a caller can see: order, the SELECT route, the schema persistence of a DDL-only batch and the
/// all-unclaimed mixed batch that still rides the single-transaction grouped path.
/// </para>
/// </summary>
public sealed class BatchPreScanAndMixedTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public BatchPreScanAndMixedTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _dbs)
        {
            await db.DisposeAsync();
        }

        foreach (var path in _paths)
        {
            try
            {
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

    private (IDatabase Db, string Path) Create(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_BatchPreScan_{name}_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = _factory.Create(path, "batch-prescan-test-password");
        _dbs.Add(db);
        return (db, path);
    }

    private IDatabase Reopen(string path)
    {
        var reopened = _factory.Create(path, "batch-prescan-test-password");
        _dbs.Add(reopened);
        return reopened;
    }

    private static long? ScalarLong(IDatabase db, string sql)
    {
        var rows = db.ExecuteQuery(sql);
        return rows.Count == 0 ? null : Convert.ToInt64(rows[0].Values.First(), CultureInfo.InvariantCulture);
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(r => string.Join("|", r.Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))))];

    /// <summary>
    /// A mixed-verb batch large enough to cross the early stop several times applies every statement in the order
    /// the caller gave it: each inserted row is deleted by the DELETE that follows it, and the canonical UPDATEs
    /// land in order (the last one wins).
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_LargeMixedVerbBatch_AppliesEveryStatementInCallerOrder()
    {
        // Arrange
        var (db, _) = Create("mixed");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
        for (var i = 1; i <= 10; i++)
        {
            db.ExecuteSQL($"INSERT INTO t (id, name, n) VALUES ({i}, 'n{i}', {i})");
        }

        List<string> batch = [];
        for (var k = 0; k < 10; k++)
        {
            batch.Add($"INSERT INTO t (id, name, n) VALUES ({100 + k}, 'new{k}', {k})");
            batch.Add($"UPDATE t SET n = {50 + k} WHERE id = 3");
            batch.Add($"DELETE FROM t WHERE id = {100 + k}");
        }

        // Act
        db.ExecuteBatchSQL(batch);

        // Assert — the 10 seeded rows remain, the transient 100..109 rows are gone (inserted then deleted),
        // and the last UPDATE of id 3 (n = 59) won.
        Assert.Equal(10L, ScalarLong(db, "SELECT COUNT(*) FROM t"));
        Assert.Equal(0L, ScalarLong(db, "SELECT COUNT(*) FROM t WHERE id >= 100"));
        Assert.Equal(59L, ScalarLong(db, "SELECT n FROM t WHERE id = 3"));
    }

    /// <summary>
    /// The async twin classifies through the same early-stop path and must produce the same rows.
    /// </summary>
    [Fact]
    public async Task ExecuteBatchSQLAsync_LargeMixedVerbBatch_MatchesTheSyncDispatcher()
    {
        // Arrange
        var (syncDb, _) = Create("mixed_sync");
        var (asyncDb, _) = Create("mixed_async");
        foreach (var db in new[] { syncDb, asyncDb })
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
        }

        List<string> batch = [];
        for (var k = 0; k < 5; k++)
        {
            batch.Add($"INSERT INTO t (id, name, n) VALUES ({k + 1}, 'n{k}', {k})");
            batch.Add($"UPDATE t SET n = {10 + k} WHERE id = {k + 1}");
            batch.Add($"DELETE FROM t WHERE id = {k + 1}");
        }

        // Act
        syncDb.ExecuteBatchSQL(batch);
        await asyncDb.ExecuteBatchSQLAsync(batch);

        // Assert — both dispatchers apply the same statements in the same order (nothing left: every row is
        // inserted, updated and then deleted).
        Assert.Empty(Rows(syncDb, "SELECT id, name, n FROM t"));
        Assert.Equal(Rows(syncDb, "SELECT id, name, n FROM t"), Rows(asyncDb, "SELECT id, name, n FROM t"));
    }

    /// <summary>
    /// A verb-mixed batch of statements no fast path claims (a computed SET, a LIKE delete) is all
    /// <c>NonInserts</c>, so it is still one homogeneous classification and runs inside the dispatcher's
    /// transaction in caller order — the early stop only triggers on a second <em>kind</em>, not on a second verb.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_MixedVerbsAllUnclaimed_StillRunsInCallerOrder()
    {
        // Arrange
        var (db, _) = Create("unclaimed");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, name, n) VALUES (1, 'a', 1)");
        db.ExecuteSQL("INSERT INTO t (id, name, n) VALUES (2, 'ab', 2)");
        db.ExecuteSQL("INSERT INTO t (id, name, n) VALUES (3, 'b', 3)");

        // Act — the UPDATE (computed SET) and the DELETE (LIKE) are both unclaimed; the second UPDATE sees the
        // rows the first two left.
        db.ExecuteBatchSQL(
        [
            "UPDATE t SET n = n + 10 WHERE id = 1",
            "DELETE FROM t WHERE name LIKE 'a%'",
            "UPDATE t SET n = n + 10 WHERE id = 3",
        ]);

        // Assert — rows 1 ('a') and 2 ('ab') were deleted by the LIKE, row 3 was updated to 13.
        Assert.Equal(["3|b|13"], Rows(db, "SELECT id, name, n FROM t"));
    }

    /// <summary>
    /// A mixed batch that holds one claimed statement (canonical DELETE) and one unclaimed statement (computed
    /// UPDATE) crosses the early stop at its second kind; the caller still sees both statements applied.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_ClaimedAndUnclaimedMixed_AppliesBothInCallerOrder()
    {
        // Arrange
        var (db, _) = Create("claimed_unclaimed");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, name, n) VALUES (1, 'a', 1)");
        db.ExecuteSQL("INSERT INTO t (id, name, n) VALUES (3, 'b', 3)");

        // Act
        db.ExecuteBatchSQL(
        [
            "UPDATE t SET n = n + 10 WHERE id = 1",
            "DELETE FROM t WHERE id = 3",
        ]);

        // Assert
        Assert.Equal(["1|a|11"], Rows(db, "SELECT id, name, n FROM t"));
    }

    /// <summary>
    /// A SELECT anywhere in the batch keeps the per-statement route (the pre-scan still finds it), and every
    /// statement around it still runs.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_WithSelectAmongStatements_StillRunsEveryStatement()
    {
        // Arrange
        var (db, _) = Create("select");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");

        // Act
        db.ExecuteBatchSQL(
        [
            "INSERT INTO t (id, name, n) VALUES (1, 'x', 1)",
            "SELECT * FROM t",
            "INSERT INTO t (id, name, n) VALUES (2, 'y', 2)",
        ]);

        // Assert
        Assert.Equal(2L, ScalarLong(db, "SELECT COUNT(*) FROM t"));
    }

    /// <summary>
    /// A DDL-only batch is homogeneous (<c>NonInserts</c> only), so it takes the classified path — and the
    /// schema-change verdict now comes from the pre-scan. The tables it creates must survive a reopen, which is
    /// what the <c>_schemaDirty</c> + <c>SaveMetadata()</c> at the end of the classified path guarantees.
    /// </summary>
    [Fact]
    public void ExecuteBatchSQL_DdlOnlyBatch_PersistsSchemaAcrossReopen()
    {
        // Arrange
        var (db, path) = Create("ddl");
        db.ExecuteSQL("CREATE TABLE seed (id INTEGER PRIMARY KEY)");

        // Act
        db.ExecuteBatchSQL(
        [
            "CREATE TABLE a (id INTEGER PRIMARY KEY, v TEXT)",
            "CREATE TABLE b (id INTEGER PRIMARY KEY, v TEXT)",
        ]);

        // Assert — the tables exist before and after a reopen.
        Assert.Empty(db.ExecuteQuery("SELECT id FROM a"));
        (db as IDisposable)?.Dispose();

        var reopened = Reopen(path);
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM a"));
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM b"));
    }
}
