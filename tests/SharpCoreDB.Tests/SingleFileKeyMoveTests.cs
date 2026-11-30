// <copyright file="SingleFileKeyMoveTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Pins owner decision D1=A (plan 009) on every UPDATE and DELETE path of single-file storage: a moved primary
/// key must not land on another row, the key set follows the move, and a DELETE releases the key again. The
/// statement-atomicity requirement — a rejected UPDATE changes nothing — is asserted with the row snapshot.
/// </summary>
public sealed class SingleFileKeyMoveTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_KeyMove_{Guid.NewGuid():N}");

    public SingleFileKeyMoveTests()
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

    private IDatabase Open(string ddl)
    {
        var path = Path.Combine(_root, $"db_{Guid.NewGuid():N}.scdb");
        var db = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        db.ExecuteSQL(ddl);
        return db;
    }

    private SingleFileTable Table(IDatabase db, string name)
    {
        Assert.True(db.TryGetTable(name, out var table));
        return Assert.IsType<SingleFileTable>(table);
    }

    private static string[] Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(r => string.Join(",", r.Values.Select(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))))];

    [Fact]
    public void Update_MovingAPrimaryKeyOntoAnExistingRow_ThrowsAndChangesNothing()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("UPDATE t SET id = 2 WHERE id = 1"));
        Assert.Equal(["1,a", "2,b"], Rows(db, "SELECT id, name FROM t").Order());
    }

    [Fact]
    public void Update_MovingAPrimaryKeyToAFreeValue_MovesTheRowAndFreesTheOldKey()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");

        db.ExecuteSQL("UPDATE t SET id = 9 WHERE id = 1");

        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1"));
        Assert.Equal(["9,a"], Rows(db, "SELECT id, name FROM t WHERE id = 9"));
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'new')");
        Assert.Equal(2, db.ExecuteQuery("SELECT id FROM t").Count);
    }

    [Fact]
    public void Update_ChangingANonKeyColumn_KeepsKeyResolution()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");

        db.ExecuteSQL("UPDATE t SET name = 'z' WHERE id = 1");

        Assert.Equal(["1,z"], Rows(db, "SELECT id, name FROM t WHERE id = 1"));
        // The untouched key still rejects a duplicate.
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t VALUES (1, 'dup')"));
    }

    [Fact]
    public void UpdateAffectedCount_ComputedOverload_MovingOntoAnExistingKey_ThrowsAndChangesNothing()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        var table = Table(db, "t");

        Assert.ThrowsAny<Exception>(() => table.UpdateAffectedCount(
            "id = 1",
            new Dictionary<string, object> { ["name"] = "x" },
            [new KeyValuePair<string, Func<Dictionary<string, object>, object?>>("id", _ => 2)]));
        Assert.Equal(["1,a", "2,b"], Rows(db, "SELECT id, name FROM t").Order());
    }

    [Fact]
    public void UpdateAffectedCount_ComputedOverload_MovingToAFreeKey_Succeeds()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        var table = Table(db, "t");

        int affected = table.UpdateAffectedCount(
            "id = 1",
            new Dictionary<string, object> { ["name"] = "x" },
            [new KeyValuePair<string, Func<Dictionary<string, object>, object?>>("id", _ => 5)]);

        Assert.Equal(1, affected);
        Assert.Equal(["5,x"], Rows(db, "SELECT id, name FROM t WHERE id = 5"));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1"));
    }

    [Fact]
    public void UpdateBatch_MovingARowOntoAnExistingKey_Throws()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        var table = Table(db, "t");

        Assert.ThrowsAny<Exception>(() => table.UpdateBatch(
            new Dictionary<object, Dictionary<string, object>> { [1] = new() { ["id"] = 2 } }));
        Assert.Equal(["1,a", "2,b"], Rows(db, "SELECT id, name FROM t").Order());
    }

    [Fact]
    public void UpdateBatch_MovingRowsToFreeKeys_RelocatesThem()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        var table = Table(db, "t");

        table.UpdateBatch(new Dictionary<object, Dictionary<string, object>>
        {
            [1] = new() { ["id"] = 7 },
            [2] = new() { ["id"] = 8 },
        });

        Assert.Equal(["7,a", "8,b"], Rows(db, "SELECT id, name FROM t").Order());
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1 OR id = 2"));
    }

    [Fact]
    public void UpdateBatch_MovingTwoRowsOntoTheSameKey_Throws()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        var table = Table(db, "t");

        Assert.ThrowsAny<Exception>(() => table.UpdateBatch(new Dictionary<object, Dictionary<string, object>>
        {
            [1] = new() { ["id"] = 5 },
            [2] = new() { ["id"] = 5 },
        }));
    }

    [Fact]
    public void UpdateByPrimaryKey_MovingOntoAnExistingKey_Throws()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");

        Assert.ThrowsAny<Exception>(() => db.UpdateByPrimaryKey("t", 1, new Dictionary<string, object> { ["id"] = 2 }));
        Assert.Equal(["1,a", "2,b"], Rows(db, "SELECT id, name FROM t").Order());
    }

    [Fact]
    public void UpdateByPrimaryKey_MovingToAFreeKey_MakesTheRowAddressableByItsNewKey()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");

        Assert.True(db.UpdateByPrimaryKey("t", 1, new Dictionary<string, object> { ["id"] = 9 }));

        Assert.Equal(["9,a"], Rows(db, "SELECT id, name FROM t WHERE id = 9"));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1"));
    }

    [Fact]
    public void DeleteByPrimaryKey_ThenReinsertTheSameKey_Succeeds()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");

        Assert.True(db.DeleteByPrimaryKey("t", 1));
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'again')");

        Assert.Equal(["1,again"], Rows(db, "SELECT id, name FROM t"));
    }

    [Fact]
    public void DeleteAll_ThenReinsertPreviouslyUsedKeys_Succeeds()
    {
        var db = Open("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");

        db.ExecuteSQL("DELETE FROM t");

        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        Assert.Equal(2, db.ExecuteQuery("SELECT id FROM t").Count);
    }

    [Fact]
    public void DeleteAffectedRows_ThenReinsertTheSameCompositeKey_Succeeds()
    {
        var db = Open("CREATE TABLE t (a INTEGER NOT NULL, b INTEGER NOT NULL, v TEXT, PRIMARY KEY (a, b))");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1, 'x')");
        var table = Table(db, "t");

        Assert.Single(table.DeleteAffectedRows("a = 1"));
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1, 'again')");

        Assert.Equal(["1,1,again"], Rows(db, "SELECT a, b, v FROM t"));
    }

    [Fact]
    public void CompositePrimaryKey_UpdateOntoAnExistingTuple_ThrowsAndChangesNothing()
    {
        var db = Open("CREATE TABLE t (a INTEGER NOT NULL, b INTEGER NOT NULL, v TEXT, PRIMARY KEY (a, b))");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1, 'x')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 2, 'y')");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("UPDATE t SET a = 2, b = 2 WHERE a = 1"));
        Assert.Equal(["1,1,x", "2,2,y"], Rows(db, "SELECT a, b, v FROM t").Order());
    }

    [Fact]
    public void CompositePrimaryKey_UpdateToAFreeTuple_SucceedsAndFreesTheOldOne()
    {
        var db = Open("CREATE TABLE t (a INTEGER NOT NULL, b INTEGER NOT NULL, v TEXT, PRIMARY KEY (a, b))");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1, 'x')");

        db.ExecuteSQL("UPDATE t SET b = 3 WHERE a = 1");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 1, 'reused')");

        Assert.Equal(["1,1,reused", "1,3,x"], Rows(db, "SELECT a, b, v FROM t").Order());
    }

    [Fact]
    public void NoCaseKey_InsertingACaseVariantOfAnExistingKey_IsRejected()
    {
        var db = Open("CREATE TABLE t (k TEXT COLLATE NOCASE PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES ('aa', '1')");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t VALUES ('AA', '2')"));
        Assert.Single(db.ExecuteQuery("SELECT k FROM t"));
    }

    [Fact]
    public void NoCaseKey_UpdateOntoACaseVariantOfAnotherRowsKey_Throws()
    {
        var db = Open("CREATE TABLE t (k TEXT COLLATE NOCASE PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES ('aa', '1')");
        db.ExecuteSQL("INSERT INTO t VALUES ('Bb', '2')");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("UPDATE t SET k = 'AA' WHERE v = '2'"));
        Assert.Equal(["1,aa", "2,Bb"], Rows(db, "SELECT v, k FROM t").Order());
    }

    [Fact]
    public void RTrimKey_TrailingWhitespaceIsIgnoredForUniqueness()
    {
        var db = Open("CREATE TABLE t (k TEXT COLLATE RTRIM PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES ('abc ', '1')");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO t VALUES ('abc', '2')"));
        Assert.Single(db.ExecuteQuery("SELECT k FROM t"));
    }

    [Fact]
    public void KeyMove_SurvivesReopen()
    {
        var path = Path.Combine(_root, $"db_{Guid.NewGuid():N}.scdb");
        var db = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("UPDATE t SET id = 9 WHERE id = 1");
        (db as IDisposable)?.Dispose();

        var reopened = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        Assert.Equal(["9,a"], Rows(reopened, "SELECT id, name FROM t WHERE id = 9"));
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO t VALUES (9, 'dup')"));
        reopened.ExecuteSQL("INSERT INTO t VALUES (1, 'free')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM t").Count);
        (reopened as IDisposable)?.Dispose();
    }
}
