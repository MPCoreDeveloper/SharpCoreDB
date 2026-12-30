// <copyright file="SingleFileRowAliasingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Issue #1155: single-file Insert/InsertBatch must not retain the caller's dictionary instance in the
/// row cache. A caller reusing or mutating its row dictionary after the call otherwise corrupts the live
/// cache and primary-key index while the directory layout keeps the serialized row untouched.
/// </summary>
public sealed class SingleFileRowAliasingTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public SingleFileRowAliasingTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_RowAlias_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string SeedTable(string name)
    {
        var path = Path.Combine(_root, name + ".scdb");
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return path;
    }

    private static void AssertRow(Dictionary<string, object> row, long id, string name)
    {
        Assert.Equal(id, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
        Assert.Equal(name, Convert.ToString(row["name"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Insert_CallerMutatesRowAfterInsert_KeepsCachedAndPersistedOriginal()
    {
        var path = SeedTable("single");
        var db = _factory.Create(path, "pw");
        try
        {
            Assert.True(db.TryGetTable("t", out var table));
            var row = new Dictionary<string, object> { ["id"] = 1L, ["name"] = "first" };
            table.Insert(row);

            row["name"] = "mutated";
            row["id"] = 99L;

            AssertRow(Assert.Single(table.Select("id = 1")), 1L, "first");
            Assert.Empty(table.Select("id = 99"));
            db.ForceSave();
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            AssertRow(Assert.Single(reopened.ExecuteQuery("SELECT * FROM t", null)), 1L, "first");
        }
        finally
        {
            reopened.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void InsertBatch_CallerMutatesRowsAfterInsert_KeepsCachedAndPersistedOriginals()
    {
        var path = SeedTable("batch");
        var db = _factory.Create(path, "pw");
        try
        {
            Assert.True(db.TryGetTable("t", out var table));
            var rows = new List<Dictionary<string, object>>
            {
                new() { ["id"] = 1L, ["name"] = "first" },
                new() { ["id"] = 2L, ["name"] = "second" },
            };
            table.InsertBatch(rows);

            rows[0]["name"] = "mutated";
            rows[0]["id"] = 98L;
            rows[1]["name"] = "mutated";
            rows[1]["id"] = 99L;

            AssertRow(Assert.Single(table.Select("id = 1")), 1L, "first");
            AssertRow(Assert.Single(table.Select("id = 2")), 2L, "second");
            Assert.Empty(table.Select("id = 98"));
            Assert.Empty(table.Select("id = 99"));
            db.ForceSave();
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            var persisted = reopened.ExecuteQuery("SELECT * FROM t ORDER BY id", null);
            Assert.Equal(2, persisted.Count);
            AssertRow(persisted[0], 1L, "first");
            AssertRow(persisted[1], 2L, "second");
        }
        finally
        {
            reopened.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
