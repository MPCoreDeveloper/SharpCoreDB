// <copyright file="PkPointReadFastPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

/// <summary>
/// CRUD parity READ slice canaries: the simple-SELECT point-lookup fast path answers a primary-key
/// `WHERE pk = @param` lookup directly from the PK B-tree (Table.TrySelectIndexedPointLookup), mirroring
/// the legacy SelectInternal route's outcome, and the storage point read fetches a small record with one
/// pread and decrypts it straight into the returned array (Storage.Append.ReadBytesFrom). These tests pin
/// the observable contract: live rows come back, missing / deleted keys come back empty, a re-inserted key
/// answers the new row, and a record too large for the single-read budget still round-trips.
/// </summary>
public sealed class PkPointReadFastPathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public PkPointReadFastPathTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_PkRead_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private IDatabase CreateDb(bool noEncrypt) => _factory.Create(_dirPath, "pw", isReadOnly: false,
        config: new DatabaseConfig { NoEncryptMode = noEncrypt, EnableAtRestRecordEncryption = !noEncrypt });

    private static List<Dictionary<string, object>> ReadById(IDatabase db, long id) =>
        db.ExecuteQuery("SELECT * FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = id });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PointRead_ReturnsLiveRow_MissingKeyIsEmpty(bool noEncrypt)
    {
        var db = CreateDb(noEncrypt);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");
            db.ExecuteSQL("INSERT INTO docs VALUES (1, 'User0', 'u0@test.com', 30, 1.5, 'payload-0')");
            db.ExecuteSQL("INSERT INTO docs VALUES (2, 'User1', 'u1@test.com', 40, 2.5, 'payload-1')");

            var row = Assert.Single(ReadById(db, 1));
            Assert.Equal("User0", row["name"]);
            Assert.Equal("u0@test.com", row["email"]);
            Assert.Equal(30L, Convert.ToInt64(row["age"]));
            Assert.Equal(1.5, Convert.ToDouble(row["score"]), 6);
            Assert.Equal("payload-0", row["data"]);

            Assert.Empty(ReadById(db, 999));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void PointRead_DeletedKey_IsEmpty_AndReinsertAnswersTheNewRow()
    {
        var db = CreateDb(noEncrypt: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");
            db.ExecuteSQL("INSERT INTO docs VALUES (1, 'old', 'old@test.com', 30, 1.5, 'payload-old')");
            db.ExecuteSQL("INSERT INTO docs VALUES (2, 'keep', 'keep@test.com', 31, 2.5, 'payload-keep')");

            db.ExecuteSQL("DELETE FROM docs WHERE id = 1");
            Assert.Empty(ReadById(db, 1));
            Assert.Single(ReadById(db, 2));

            db.ExecuteSQL("INSERT INTO docs VALUES (1, 'new', 'new@test.com', 32, 3.5, 'payload-new')");
            var row = Assert.Single(ReadById(db, 1));
            Assert.Equal("new", row["name"]);
            Assert.Equal("payload-new", row["data"]);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void PointRead_AfterDropAndRecreate_SamePath_AnswersTheNewTable()
    {
        var db = CreateDb(noEncrypt: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");
            db.ExecuteSQL("INSERT INTO docs VALUES (1, 'first', 'first@test.com', 30, 1.5, 'payload-first')");
            db.Flush();
            Assert.Single(ReadById(db, 1));

            // DROP TABLE must drop the storage-level cached handles with the table: the cached read handle is
            // opened with FileShare.Delete, so the delete succeeds while the handle keeps the deleted file
            // alive and a later read at the same path would still serve the dropped row.
            db.ExecuteSQL("DROP TABLE docs");
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");
            db.ExecuteSQL("INSERT INTO docs VALUES (1, 'second', 'second@test.com', 31, 2.5, 'payload-second')");
            db.Flush();

            var row = Assert.Single(ReadById(db, 1));
            Assert.Equal("second", row["name"]);
            Assert.Equal("payload-second", row["data"]);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void PointRead_RecordLargerThanSingleReadBudget_RoundTrips()
    {
        var db = CreateDb(noEncrypt: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");

            // 900-char value: the fixed-width record's overflow payload is well above the single-pread budget,
            // so the read takes the two-read fallback in ReadBytesFrom and still has to come back intact.
            var big = new string('x', 900);
            Assert.True(big.Length > 508);
            db.ExecuteSQL($"INSERT INTO docs VALUES (1, '{big}', 'big@test.com', 30, 1.5, 'payload-big')");

            var row = Assert.Single(ReadById(db, 1));
            Assert.Equal(big, row["name"]);
            Assert.Equal("payload-big", row["data"]);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
