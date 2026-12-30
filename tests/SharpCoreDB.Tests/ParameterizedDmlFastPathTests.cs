// <copyright file="ParameterizedDmlFastPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Round 2 (T031/T032): parameterised UPDATE/DELETE by primary key must use the structured index path
/// instead of re-parsing a ~300 KB AST and scanning every row per call, while every non-simple shape keeps
/// the established AST/binder fallback with identical SQL semantics.
/// </summary>
public sealed class ParameterizedDmlFastPathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public ParameterizedDmlFastPathTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_ParamDml_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private Database Open() => (Database)_factory.Create(_dir, "pw", isReadOnly: false, config: new DatabaseConfig
    {
        NoEncryptMode = true,
    });

    private static Dictionary<string, object?> P(params (string Name, object? Value)[] pairs)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs)
        {
            result[name] = value;
        }

        return result;
    }

    [Fact]
    public void UpdateParameterizedByPrimaryKey_UpdatesOnlyTargetAndSurvivesReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, grp INTEGER NOT NULL)");
            db.ExecuteSQL("INSERT INTO items (id, name, score, grp) VALUES (1, 'one', 1.5, 1), (2, 'two', 2.5, 2), (3, 'three', 3.5, 3)");

            db.ExecuteSQL(
                "UPDATE items SET name = @name, score = @score WHERE id = @id",
                P(("@name", "changed"), ("@score", 22.5), ("@id", 2L)));

            var updated = Assert.Single(db.ExecuteQuery("SELECT * FROM items WHERE id = @id", P(("@id", 2L))));
            Assert.Equal("changed", Convert.ToString(updated["name"], CultureInfo.InvariantCulture));
            Assert.Equal(22.5, Convert.ToDouble(updated["score"], CultureInfo.InvariantCulture));
            var untouched = Assert.Single(db.ExecuteQuery("SELECT * FROM items WHERE id = @id", P(("@id", 1L))));
            Assert.Equal("one", Convert.ToString(untouched["name"], CultureInfo.InvariantCulture));
            db.Flush();
        }

        using (var reopened = Open())
        {
            var row = Assert.Single(reopened.ExecuteQuery("SELECT * FROM items WHERE id = @id", P(("@id", 2L))));
            Assert.Equal("changed", Convert.ToString(row["name"], CultureInfo.InvariantCulture));
            Assert.Equal(22.5, Convert.ToDouble(row["score"], CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void DeleteParameterizedByPrimaryKey_DeletesTargetAndCascadesForeignKey()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE CASCADE)");
        db.ExecuteSQL("INSERT INTO p (id, name) VALUES (1, 'keep'), (2, 'drop')");
        db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (10, 1), (20, 2)");

        db.ExecuteSQL("DELETE FROM p WHERE id = @id", P(("@id", 2L)));

        Assert.Single(db.ExecuteQuery("SELECT * FROM p"));
        var child = Assert.Single(db.ExecuteQuery("SELECT * FROM c"));
        Assert.Equal(1L, Convert.ToInt64(child["pid"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ParameterizedDml_CachedAst_ReusesTemplateAcrossParametersAndFallsBackForComplexShapes()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, n INTEGER NOT NULL, grp INTEGER)");
        var seed = new List<Dictionary<string, object>>();
        for (int i = 1; i <= 30; i++)
        {
            seed.Add(new Dictionary<string, object> { ["id"] = i, ["name"] = $"n{i}", ["n"] = i, ["grp"] = i % 3 });
        }
        db.InsertBatch("items", seed);

        const string updateSql = "UPDATE items SET n = @n WHERE id = @id";
        for (int i = 1; i <= 20; i++)
        {
            db.ExecuteSQL(updateSql, P(("@n", 100 + i), ("@id", i)));
        }

        var rows = db.ExecuteQuery("SELECT id, n FROM items WHERE id <= @max", P(("@max", 20L)));
        Assert.Equal(20, rows.Count);
        foreach (var row in rows)
        {
            long id = Convert.ToInt64(row["id"], CultureInfo.InvariantCulture);
            Assert.Equal(100 + id, Convert.ToInt64(row["n"], CultureInfo.InvariantCulture));
        }

        const string deleteSql = "DELETE FROM items WHERE id = @id";
        for (int i = 1; i <= 5; i++)
        {
            db.ExecuteSQL(deleteSql, P(("@id", i)));
        }
        Assert.Equal(25, db.ExecuteQuery("SELECT * FROM items").Count);

        // Complex shapes keep their fallback semantics: computed SET, compound WHERE, non-PK equality and alias.
        db.ExecuteSQL("UPDATE items SET n = n + 1 WHERE id = @id", P(("@id", 10)));
        db.ExecuteSQL("UPDATE items SET n = @n WHERE id = @id AND grp = @grp", P(("@n", 777), ("@id", 11), ("@grp", 2)));
        db.ExecuteSQL("UPDATE items SET n = @n WHERE grp = @grp", P(("@n", 555), ("@grp", 0)));
        Assert.Equal(111, Convert.ToInt64(Assert.Single(db.ExecuteQuery("SELECT n FROM items WHERE id = 10"))["n"], CultureInfo.InvariantCulture));
        Assert.Equal(777, Convert.ToInt64(Assert.Single(db.ExecuteQuery("SELECT n FROM items WHERE id = 11"))["n"], CultureInfo.InvariantCulture));
        Assert.All(db.ExecuteQuery("SELECT grp, n FROM items WHERE grp = 0"),
            row => Assert.Equal(555, Convert.ToInt64(row["n"], CultureInfo.InvariantCulture)));

        db.ExecuteSQL("UPDATE items AS x SET n = @n WHERE x.id = @id", P(("@n", 888), ("@id", 12)));
        Assert.Equal(888, Convert.ToInt64(Assert.Single(db.ExecuteQuery("SELECT n FROM items WHERE id = 12"))["n"], CultureInfo.InvariantCulture));

        // Non-simple DELETE keeps the binder path and still honours the predicate.
        db.ExecuteSQL("DELETE FROM items WHERE grp = @grp AND id >= @min", P(("@grp", 1), ("@min", 25)));
        Assert.DoesNotContain(db.ExecuteQuery("SELECT * FROM items"), row =>
            Convert.ToInt32(row["grp"], CultureInfo.InvariantCulture) == 1 &&
            Convert.ToInt64(row["id"], CultureInfo.InvariantCulture) >= 25);
    }

    [Fact]
    public void DeleteParameterizedWithRestrictForeignKey_StillThrows()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE p (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE RESTRICT)");
        db.ExecuteSQL("INSERT INTO p (id) VALUES (1)");
        db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (10, 1)");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DELETE FROM p WHERE id = @id", P(("@id", 1L))));
        Assert.Single(db.ExecuteQuery("SELECT * FROM p"));
    }

    [Fact]
    public void ParameterizedPrimaryKeyTextWithApostropheAndNull_UsesStructuredPathSafely()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO kv (k, v) VALUES ('plain', 'a'), ('O''Brien', 'b')");

        db.ExecuteSQL("UPDATE kv SET v = @v WHERE k = @k", P(("@v", "updated"), ("@k", "O'Brien")));
        Assert.Equal("updated", Convert.ToString(Assert.Single(db.ExecuteQuery("SELECT v FROM kv WHERE k = @k", P(("@k", "O'Brien"))))["v"], CultureInfo.InvariantCulture));

        db.ExecuteSQL("DELETE FROM kv WHERE k = @k", P(("@k", "O'Brien")));
        Assert.Single(db.ExecuteQuery("SELECT * FROM kv"));
        db.ExecuteSQL("DELETE FROM kv WHERE k = @k", P(("@k", null)));
        Assert.Single(db.ExecuteQuery("SELECT * FROM kv"));
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void ParameterizedUpdateAndDeleteByPrimaryKey_StayBelowPerStatementAllocationCeiling()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, grp INTEGER NOT NULL)");
        var seed = new List<Dictionary<string, object>>(500);
        for (int i = 1; i <= 500; i++)
        {
            seed.Add(new Dictionary<string, object> { ["id"] = i, ["name"] = $"n{i}", ["score"] = i * 0.25, ["grp"] = i % 10 });
        }
        db.InsertBatch("items", seed);
        db.Flush();

        var updateParams = P(("@name", "warm"), ("@score", 1.0), ("@id", 1L));
        for (int i = 1; i <= 20; i++)
        {
            updateParams["@id"] = (long)i;
            db.ExecuteSQL("UPDATE items SET name = @name, score = @score WHERE id = @id", updateParams);
        }

        long beforeUpdate = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 21; i <= 120; i++)
        {
            updateParams["@id"] = (long)i;
            db.ExecuteSQL("UPDATE items SET name = @name, score = @score WHERE id = @id", updateParams);
        }
        double updateBytes = (GC.GetAllocatedBytesForCurrentThread() - beforeUpdate) / 100.0;

        var deleteParams = P(("@id", 1L));
        for (int i = 1; i <= 20; i++)
        {
            deleteParams["@id"] = (long)(200 + i);
            db.ExecuteSQL("DELETE FROM items WHERE id = @id", deleteParams);
        }

        long beforeDelete = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 21; i <= 120; i++)
        {
            deleteParams["@id"] = (long)(200 + i);
            db.ExecuteSQL("DELETE FROM items WHERE id = @id", deleteParams);
        }
        double deleteBytes = (GC.GetAllocatedBytesForCurrentThread() - beforeDelete) / 100.0;

        Assert.True(updateBytes <= 50_000, $"parameterised UPDATE allocated {updateBytes:N1} B/op (ceiling 50,000)");
        Assert.True(deleteBytes <= 50_000, $"parameterised DELETE allocated {deleteBytes:N1} B/op (ceiling 50,000)");
    }
}
