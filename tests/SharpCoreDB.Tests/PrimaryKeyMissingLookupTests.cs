// <copyright file="PrimaryKeyMissingLookupTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Round 3 (T034): a simple primary-key equality lookup that misses (or hits a pending/committed
/// tombstone) must be answered as empty from the authoritative PK B-tree instead of falling through to a
/// full table scan. The tests also pin SQLite affinity literals and non-binary collations that still need
/// the legacy predicate path, plus a deterministic allocation canary that was red before the change.
/// </summary>
public sealed class PrimaryKeyMissingLookupTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public PrimaryKeyMissingLookupTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_PkMissing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private Database Open(bool noEncrypt = true) => (Database)_factory.Create(_dir, "pw", isReadOnly: false,
        config: new DatabaseConfig { NoEncryptMode = noEncrypt, EnableAtRestRecordEncryption = !noEncrypt });

    private static Dictionary<string, object?> P(params (string Name, object? Value)[] pairs)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs)
        {
            result[name] = value;
        }

        return result;
    }

    private static List<Dictionary<string, object>> ReadParam(Database db, long id) =>
        db.ExecuteQuery("SELECT * FROM items WHERE id = @id", P(("@id", id)));

    private static List<Dictionary<string, object>> ReadLiteral(Database db, long id) =>
        db.ExecuteQuery($"SELECT * FROM items WHERE id = {id.ToString(CultureInfo.InvariantCulture)}", null);

    private static void SeedItems(Database db, int rows)
    {
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, grp INTEGER NOT NULL)");
        var seed = new List<Dictionary<string, object>>(rows);
        for (int i = 1; i <= rows; i++)
        {
            seed.Add(new Dictionary<string, object>
            {
                ["id"] = (long)i,
                ["name"] = $"User{i:D4}",
                ["score"] = i * 0.25,
                ["grp"] = i % 10,
            });
        }

        db.InsertBatch("items", seed);
        db.Flush();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointLookup_DeletedAndMissingPrimaryKeys_ReturnEmptyOnEveryPath(bool noEncrypt)
    {
        using (var db = Open(noEncrypt))
        {
            SeedItems(db, 50);
            Assert.True(db.TryGetTable("items", out var tableObj));
            var table = (Table)tableObj!;

            db.BeginStorageTransactionOnly();
            foreach (long id in new[] { 5L, 6L, 7L })
            {
                db.ExecuteSQL("DELETE FROM items WHERE id = @id", P(("@id", id)));
            }

            // Pending transaction tombstones: parameterized, literal and direct SelectInternal paths.
            Assert.Empty(ReadParam(db, 5));
            Assert.Empty(ReadParam(db, 999));
            Assert.Empty(ReadLiteral(db, 5));
            Assert.Empty(ReadLiteral(db, 999));
            Assert.Empty(table.Select("id = 5"));
            Assert.Empty(table.Select("id = 999"));
            Assert.Single(ReadParam(db, 10));
            Assert.Single(ReadLiteral(db, 10));

            db.CommitStorageTransaction();

            // Committed tombstones keep the same answers.
            Assert.Empty(ReadParam(db, 6));
            Assert.Empty(ReadLiteral(db, 7));
            Assert.Empty(table.Select("id = 6"));
            Assert.Single(ReadParam(db, 10));

            // A re-inserted key answers the new row.
            db.ExecuteSQL("INSERT INTO items (id, name, score, grp) VALUES (5, 'again', 9.5, 1)");
            var reinserted = Assert.Single(ReadParam(db, 5));
            Assert.Equal("again", Convert.ToString(reinserted["name"], CultureInfo.InvariantCulture));
            Assert.Equal("again", Convert.ToString(Assert.Single(table.Select("id = 5"))["name"], CultureInfo.InvariantCulture));
            db.Flush();
        }

        using var reopened = Open(noEncrypt);
        Assert.Single(ReadParam(reopened, 5));
        Assert.Empty(ReadParam(reopened, 6));
        Assert.Empty(ReadLiteral(reopened, 999));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointLookup_AffinitySensitiveLiterals_KeepSqliteAnswers(bool noEncrypt)
    {
        using var db = Open(noEncrypt);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a'), (2, 'b'), (42, 'z')");

        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = '1'", null));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = '1.0'", null));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = ' 1 '", null));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = '01'", null));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = ' 42 '", null));
        Assert.Single(db.ExecuteQuery("SELECT * FROM t WHERE id = '2.0'", null));
        Assert.Empty(db.ExecuteQuery("SELECT * FROM t WHERE id = 'abc'", null));
        Assert.Empty(db.ExecuteQuery("SELECT * FROM t WHERE id = 999", null));

        Assert.True(db.TryGetTable("t", out var tableObj));
        var table = (Table)tableObj!;
        Assert.Single(table.Select("id = '1.0'"));
        Assert.Single(table.Select("id = ' 42 '"));
        Assert.Empty(table.Select("id = 'abc'"));
        Assert.Empty(table.Select("id = 999"));
    }

    [Fact]
    public void PointLookup_NoCasePrimaryKey_KeepsCollationLookup()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE names (k TEXT PRIMARY KEY COLLATE NOCASE, v TEXT)");
        db.ExecuteSQL("INSERT INTO names VALUES ('Alice', 'a')");
        db.ExecuteSQL("INSERT INTO names VALUES ('Bob', 'b')");

        Assert.Single(db.ExecuteQuery("SELECT * FROM names WHERE k = @k", P(("@k", "alice"))));
        Assert.Single(db.ExecuteQuery("SELECT * FROM names WHERE k = @k", P(("@k", "ALICE"))));
        Assert.Single(db.ExecuteQuery("SELECT * FROM names WHERE k = 'alice'", null));
        Assert.Empty(db.ExecuteQuery("SELECT * FROM names WHERE k = @k", P(("@k", "carol"))));
        Assert.Empty(db.ExecuteQuery("SELECT * FROM names WHERE k = 'carol'", null));
    }

    [Trait("Category", "Allocation")]
    [Fact]
    public void PointLookup_MissingAndDeletedPrimaryKeys_StayBelowFullScanAllocationCeiling()
    {
        using var db = Open(noEncrypt: false);
        SeedItems(db, 500);
        Assert.True(db.TryGetTable("items", out var tableObj));
        var table = (Table)tableObj!;
        var rp = P(("@id", 1L));
        var dp = P(("@id", 1L));

        db.BeginStorageTransactionOnly();
        for (int i = 1; i <= 100; i++)
        {
            dp["@id"] = (long)i;
            db.ExecuteSQL("DELETE FROM items WHERE id = @id", dp);
        }

        // Warm both branches (live row + tombstoned slot) before measuring.
        for (int i = 0; i < 100; i++)
        {
            rp["@id"] = 101L + (i % 400);
            _ = db.ExecuteQuery("SELECT * FROM items WHERE id = @id", rp);
            rp["@id"] = 1L + (i % 100);
            _ = db.ExecuteQuery("SELECT * FROM items WHERE id = @id", rp);
            _ = db.ExecuteQuery("SELECT * FROM items WHERE id = 5", null);
            _ = table.Select("id = 5");
        }

        const int iterations = 500;
        const long ceiling = 25_000;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            rp["@id"] = 1L + (i % 100);
            _ = db.ExecuteQuery("SELECT * FROM items WHERE id = @id", rp);
        }

        long paramPerOp = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        Assert.True(paramPerOp < ceiling, $"parameterized deleted-key point lookup allocated {paramPerOp} B/op (ceiling {ceiling})");

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = db.ExecuteQuery("SELECT * FROM items WHERE id = 5", null);
        }

        long literalPerOp = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        Assert.True(literalPerOp < ceiling, $"literal deleted-key point lookup allocated {literalPerOp} B/op (ceiling {ceiling})");

        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = table.Select("id = 5");
        }

        long directPerOp = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        Assert.True(directPerOp < ceiling, $"direct SelectInternal deleted-key lookup allocated {directPerOp} B/op (ceiling {ceiling})");

        db.RollbackStorageTransaction();
    }
}
