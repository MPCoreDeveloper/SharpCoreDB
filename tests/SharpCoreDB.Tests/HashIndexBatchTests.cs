// <copyright file="HashIndexBatchTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T014 (#1127) regression canaries for hash-index batch growth and key-slice reuse: large
/// <c>AddBatchKeys</c> growth, duplicate/unique semantics, partial batch removal, clear/rebuild,
/// and a table batch insert that maintains two secondary hash indexes through the shared key slice.
/// </summary>
public sealed class HashIndexBatchTests
{
    [Fact]
    public void AddBatchKeys_LargeBatchWithDuplicates_GrowsAndKeepsEveryLookup()
    {
        var index = new HashIndex("docs", "name");
        const int count = 12_345;
        var keys = new object?[count];
        var positions = new long[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = $"k{i % 7_000}";
            positions[i] = (long)i * 3;
        }

        index.AddBatchKeys(keys, positions);

        Assert.Equal(7_000, index.Count);
        var stats = index.GetStatistics();
        Assert.Equal(7_000, stats.UniqueKeys);
        Assert.Equal(count, stats.TotalRows);
        Assert.Equal(new long[] { 0L, 7_000L * 3 }, index.LookupPositions("k0"));
        Assert.Equal(new long[] { 6_999L * 3 }, index.LookupPositions("k6999"));
        Assert.Equal(new long[] { 5_000L * 3, 12_000L * 3 }, index.LookupPositions("k5000"));
        Assert.Equal(new long[] { 6_000L * 3 }, index.LookupPositions("k6000"));
        Assert.Empty(index.LookupPositions("missing"));

        // Second batch on a non-empty index keeps the same semantics and does not lose earlier rows.
        var moreKeys = new object?[] { "k0", "new-key", null };
        var morePositions = new long[] { 100_000, 100_001, 100_002 };
        index.AddBatchKeys(moreKeys, morePositions);
        Assert.Equal(7_001, index.Count);
        Assert.Equal(new long[] { 0L, 21_000L, 100_000L }, index.LookupPositions("k0"));
        Assert.Equal(new long[] { 6_999L * 3 }, index.LookupPositions("k6999"));
        Assert.Single(index.LookupPositions("new-key"));
    }

    [Fact]
    public void AddBatchKeys_UniqueIndex_DuplicateAgainstExistingRowThrowsAndKeepsOriginal()
    {
        var index = new HashIndex("users", "email", collation: CollationType.Binary, isUnique: true);
        index.AddBatchKeys(new object?[] { "a@x", "b@x" }, new long[] { 10, 20 });

        Assert.Throws<InvalidOperationException>(() =>
            index.AddBatchKeys(new object?[] { "c@x", "a@x" }, new long[] { 30, 40 }));

        Assert.Equal(10, Assert.Single(index.LookupPositions("a@x")));
        Assert.Equal(20, Assert.Single(index.LookupPositions("b@x")));
        Assert.Single(index.LookupPositions("c@x"));
    }

    [Fact]
    public void AddBatchKeys_ThenRemoveBatchKeys_AndClear_RoundTrips()
    {
        var index = new HashIndex("docs", "name");
        index.AddBatchKeys(new object?[] { "a", "b", "a", "c" }, new long[] { 1, 2, 3, 4 });
        index.RemoveBatchKeys(new object?[] { "a", "c" }, new long[] { 1, 4 });

        Assert.Equal(new long[] { 3L }, index.LookupPositions("a"));
        Assert.Equal(new long[] { 2L }, index.LookupPositions("b"));
        Assert.Empty(index.LookupPositions("c"));

        index.Clear();
        Assert.Equal(0, index.Count);

        index.AddBatchKeys(new object?[] { "x", "y" }, new long[] { 7, 8 });
        Assert.Equal(new long[] { 7L }, index.LookupPositions("x"));
        Assert.Equal(new long[] { 8L }, index.LookupPositions("y"));
    }

    [Fact]
    public void InsertBatch_TwoSecondaryHashIndexes_ReusesBatchKeySliceAndMaintainsBoth()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var dir = Path.Combine(Path.GetTempPath(), $"SCDB_HashBatch_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var db = (Database)factory.Create(dir, "pw", isReadOnly: false, config: new DatabaseConfig
            {
                NoEncryptMode = true,
            });
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, category TEXT, score INTEGER)");
            db.Insert("docs", new Dictionary<string, object> { ["id"] = 1, ["name"] = "seed", ["category"] = "seedcat", ["score"] = 0 });

            var rows = new List<Dictionary<string, object>>(2_000);
            for (int i = 2; i <= 2_001; i++)
            {
                rows.Add(new Dictionary<string, object>
                {
                    ["id"] = i,
                    ["name"] = $"name{i}",
                    ["category"] = $"cat{i % 5}",
                    ["score"] = i,
                });
            }

            db.InsertBatch("docs", rows);

            Assert.Single(db.ExecuteQuery("SELECT * FROM docs WHERE name = 'name42'"));
            int totalInCategories = 0;
            for (int c = 0; c < 5; c++)
            {
                var bucket = db.ExecuteQuery($"SELECT * FROM docs WHERE category = 'cat{c}'");
                Assert.Equal(400, bucket.Count);
                totalInCategories += bucket.Count;
            }

            Assert.Equal(2_000, totalInCategories);
            Assert.Single(db.ExecuteQuery("SELECT * FROM docs WHERE category = 'seedcat'"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
