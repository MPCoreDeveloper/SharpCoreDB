// <copyright file="SingleFileFlushRoundTripTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Round-trip coverage for the single-file flush fast path (2026-12-17): the JSON row cache is serialized
/// directly (DBNull mapped to null by <c>PolymorphicObjectConverter</c> instead of cloning every row), and the
/// freshly built data/overflow arrays are handed to the storage provider without a second copy. Both must
/// persist and reload exactly as before on the JSON and fixed-width single-file layouts.
/// </summary>
public sealed class SingleFileFlushRoundTripTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public SingleFileFlushRoundTripTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SingleFileFlush_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dirPath);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, recursive: true); } catch { }
    }

#pragma warning disable CS0618
    private SingleFileDatabase Open(string path) =>
        (SingleFileDatabase)_factory.Create(path, "pw");

    [Fact]
    public void JsonTable_SingleRowInserts_WithNullAndValues_RoundTripAfterReopen()
    {
        string path = Path.Combine(_dirPath, "json.scdb");

        using (var db = Open(path))
        {
            db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
            db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User0', NULL, 20, 0.0, 'payload-0')");
            db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User1', 'user1@test.com', 21, 1.5, 'payload-1')");
            db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User2', 'user2@test.com', 22, 2.5, NULL)");
            db.Flush();
        }

        using (var reopened = Open(path))
        {
            var rows = reopened.ExecuteQuery("SELECT * FROM docs ORDER BY name");
            Assert.Equal(3, rows.Count);

            var first = rows.Single(r => (string)r["name"]! == "User0");
            Assert.True(first["email"] is null or DBNull);
            Assert.Equal(20, Convert.ToInt32(first["age"]));
            Assert.Equal("payload-0", first["data"]);

            var second = rows.Single(r => (string)r["name"]! == "User1");
            Assert.Equal("user1@test.com", second["email"]);
            Assert.Equal(1.5, Convert.ToDouble(second["score"]));

            var third = rows.Single(r => (string)r["name"]! == "User2");
            Assert.True(third["data"] is null or DBNull);
        }
    }

    [Fact]
    public void FixedWidthTable_InsertsAndOverflowValues_RoundTripAfterReopen()
    {
        string path = Path.Combine(_dirPath, "fixed.scdb");
        string longNote = new string('n', 128);

        using (var db = Open(path))
        {
            db.ExecuteSQL("CREATE TABLE fd (id INTEGER PRIMARY KEY, name TEXT, note TEXT)");
            db.ExecuteSQL("INSERT INTO fd (id, name, note) VALUES (1, 'alpha', 'short')");
            db.ExecuteSQL($"INSERT INTO fd (id, name, note) VALUES (2, 'beta', '{longNote}')");
            db.ExecuteSQL("INSERT INTO fd (id, name, note) VALUES (3, 'gamma', NULL)");
            db.Flush();
        }

        using (var reopened = Open(path))
        {
            var rows = reopened.ExecuteQuery("SELECT * FROM fd ORDER BY id");
            Assert.Equal(3, rows.Count);
            Assert.Equal("alpha", rows[0]["name"]);
            Assert.Equal("short", rows[0]["note"]);
            Assert.Equal("beta", rows[1]["name"]);
            Assert.Equal(longNote, rows[1]["note"]);
            Assert.True(rows[2]["note"] is null or DBNull);
        }
    }
#pragma warning restore CS0618
}
