// <copyright file="UpdateSetBatchTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Behavioural matrix for the batch UPDATE paths after U1/U3 (2026-12-16): the classifier's canonical shape
/// now carries its single assignment in <see cref="DataStructures.UpdateSet"/> instead of a per-statement
/// dictionary, and the UPDATE core caches the key-column set-up across operations. These tests pin that the
/// canonical value types, the non-canonical fallbacks and the prepared/structured entry points all still
/// produce the same rows they did before the change.
/// </summary>
public sealed class UpdateSetBatchTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public UpdateSetBatchTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_UpdateSetBatch_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (Directory.Exists(_dirPath + "_single")) Directory.Delete(_dirPath + "_single", true); } catch { }
    }

    private Database CreateDatabaseWithRows()
    {
        var db = (Database)_factory.Create(_dirPath, "pwd");
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, n INTEGER, s TEXT, r REAL)");
        for (var i = 1; i <= 6; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO items (id, n, s, r) VALUES (@id, @n, @s, @r)",
                new Dictionary<string, object?>
                {
                    ["@id"] = i,
                    ["@n"] = 0,
                    ["@s"] = "seed",
                    ["@r"] = 0.0,
                });
        }

        return db;
    }

    private static object? Value(IDatabase db, int id, string column)
    {
        var rows = db.ExecuteQuery($"SELECT {column} FROM items WHERE id = @id",
            new Dictionary<string, object?> { ["@id"] = id });
        Assert.Single(rows);
        foreach (var key in rows[0].Keys)
        {
            if (key.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return rows[0][key];
            }
        }

        throw new InvalidOperationException($"Column '{column}' missing from the result row.");
    }

    [Fact]
    public void CanonicalUpdateBatch_AllValueTypes_AppliedToEveryRow()
    {
        using var db = CreateDatabaseWithRows();

        db.ExecuteBatchSQL(
        [
            "UPDATE items SET n = 42 WHERE id = 1",
            "UPDATE items SET s = 'hello world' WHERE id = 2",
            "UPDATE items SET r = 1.5 WHERE id = 3",
            "UPDATE items SET s = 'a,b' WHERE id = 4",
            "UPDATE items SET s = NULL WHERE id = 5",
        ]);

        Assert.Equal(42L, Convert.ToInt64(Value(db, 1, "n"), CultureInfo.InvariantCulture));
        Assert.Equal("hello world", Value(db, 2, "s"));
        Assert.Equal(1.5, Convert.ToDouble(Value(db, 3, "r"), CultureInfo.InvariantCulture));
        Assert.Equal("a,b", Value(db, 4, "s"));
        var nullText = Value(db, 5, "s");
        Assert.True(nullText is null or DBNull, $"Expected NULL, got '{nullText}'.");
        Assert.Equal("seed", Value(db, 6, "s"));
    }

    [Fact]
    public void NonCanonicalUpdateBatch_MultiColumnQuotedAndComputed_FallBackAndApply()
    {
        using var db = CreateDatabaseWithRows();

        db.ExecuteBatchSQL(
        [
            "UPDATE items SET \"s\" = 'quoted' WHERE id = 1",
            "UPDATE items SET n = 8, s = 'multi' WHERE id = 2",
            "UPDATE items SET n = n + 2 WHERE id = 3",
        ]);

        // Every row must still exist: a quoted SET column is an UPDATE that the UPDATE classifier declines,
        // and it must never be re-read as a DELETE by the batch dispatcher.
        var count = db.ExecuteQuery("SELECT COUNT(*) AS c FROM items");
        Assert.Equal(6L, Convert.ToInt64(count[0]["c"], CultureInfo.InvariantCulture));

        Assert.Equal("quoted", Value(db, 1, "s"));
        Assert.Equal(8L, Convert.ToInt64(Value(db, 2, "n"), CultureInfo.InvariantCulture));
        Assert.Equal("multi", Value(db, 2, "s"));
        Assert.Equal(2L, Convert.ToInt64(Value(db, 3, "n"), CultureInfo.InvariantCulture));
        Assert.Equal("seed", Value(db, 4, "s"));
    }

    [Fact]
    public void PreparedUpdateBatch_WithTypedValuesAndNull_MatchesTheRawBatch()
    {
        using var db = CreateDatabaseWithRows();

        var affected = db.ExecuteBatchPrepared(
            "UPDATE items SET s = @s WHERE id = @id",
            [
                new Dictionary<string, object?> { ["@s"] = "prepared-1", ["@id"] = 1 },
                new Dictionary<string, object?> { ["@s"] = null, ["@id"] = 2 },
            ]);

        Assert.Equal(2, affected);
        Assert.Equal("prepared-1", Value(db, 1, "s"));
        var nullText = Value(db, 2, "s");
        Assert.True(nullText is null or DBNull, $"Expected NULL, got '{nullText}'.");
        Assert.Equal("seed", Value(db, 3, "s"));
    }

    [Fact]
    public void SingleRowUpdateAndStructuredBatch_StillApplyAfterTheUpdateSetConversion()
    {
        using var db = CreateDatabaseWithRows();

        // Single-row UPDATE goes through the public Dictionary overload (implicit UpdateSet conversion).
        db.ExecuteSQL("UPDATE items SET n = 5, s = 'single' WHERE id = 1");

        // Structured batch API keeps its dictionary shapes.
        var updated = db.UpdateBatch("items",
        [
            ("id", (object?)2, new Dictionary<string, object> { ["n"] = 6 }),
            ("id", (object?)3, new Dictionary<string, object> { ["n"] = 7 }),
        ]);

        Assert.Equal(2, updated);
        Assert.Equal(5L, Convert.ToInt64(Value(db, 1, "n"), CultureInfo.InvariantCulture));
        Assert.Equal("single", Value(db, 1, "s"));
        Assert.Equal(6L, Convert.ToInt64(Value(db, 2, "n"), CultureInfo.InvariantCulture));
        Assert.Equal(7L, Convert.ToInt64(Value(db, 3, "n"), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void SingleRowUpdate_WithBatchMaintainedRows_ProducesTheSameCanonicalResult()
    {
        // A canonical statement executed one at a time (the single-row path) and through a batch must agree;
        // the batch path is the one whose classifier now builds the single-assignment UpdateSet.
        using var batchDb = CreateDatabaseWithRows();
        using var singleDb = (Database)_factory.Create(_dirPath + "_single", "pwd");
        singleDb.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, n INTEGER, s TEXT, r REAL)");
        for (var i = 1; i <= 2; i++)
        {
            singleDb.ExecuteSQL(
                "INSERT INTO items (id, n, s, r) VALUES (@id, @n, @s, @r)",
                new Dictionary<string, object?> { ["@id"] = i, ["@n"] = 0, ["@s"] = "seed", ["@r"] = 0.0 });
        }

        batchDb.ExecuteBatchSQL(
        [
            "UPDATE items SET n = 11, s = 'x' WHERE id = 1",
            "UPDATE items SET r = 2.25 WHERE id = 2",
        ]);
        singleDb.ExecuteSQL("UPDATE items SET r = 2.25 WHERE id = 2");
        singleDb.ExecuteSQL("UPDATE items SET n = 11, s = 'x' WHERE id = 1");

        Assert.Equal(11L, Convert.ToInt64(Value(batchDb, 1, "n"), CultureInfo.InvariantCulture));
        Assert.Equal(11L, Convert.ToInt64(Value(singleDb, 1, "n"), CultureInfo.InvariantCulture));
        Assert.Equal(2.25, Convert.ToDouble(Value(batchDb, 2, "r"), CultureInfo.InvariantCulture));
        Assert.Equal(2.25, Convert.ToDouble(Value(singleDb, 2, "r"), CultureInfo.InvariantCulture));
    }
}
