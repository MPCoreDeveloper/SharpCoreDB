// <copyright file="SingleFileCollationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Pins owner decision D2=A (plan 009): a column's declared `COLLATE NOCASE` is parsed, persisted in the
/// single-file column entry (bits 8-11 of the flags) and honoured by the WHERE evaluator and ORDER BY, on
/// both the first session and a reopen. A column without a declared collation stays BINARY.
/// </summary>
public sealed class SingleFileCollationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _scdbPath;

    public SingleFileCollationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Collation_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private IDatabase Open() =>
        _factory.CreateWithOptions(_scdbPath, "pw", DatabaseOptions.CreateSingleFileDefault());

    private static void Seed(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, nc TEXT COLLATE NOCASE)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'alpha', 'bb')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'beta', 'Dddd')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'gamma', 'aaa')");
    }

    private static int[] Ids(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(r => Convert.ToInt32(r["id"])).ToArray();

    [Fact]
    public void NoCaseColumn_WhereEquality_IsCaseInsensitive_AndSurvivesReopen()
    {
        var db = Open();
        try { Seed(db); }
        finally { (db as IDisposable)?.Dispose(); }

        // Reopen: the collation must come back from the persisted column entry.
        db = Open();
        try
        {
            Assert.Equal(new[] { 2 }, Ids(db, "SELECT id FROM t WHERE nc = 'DDDD'"));
            Assert.Equal(new[] { 2 }, Ids(db, "SELECT id FROM t WHERE nc = 'dddd'"));
            // OrdinalIgnoreCase: only 'Dddd' sorts above 'bb'; ordinal would answer none.
            Assert.Equal(new[] { 2 }, Ids(db, "SELECT id FROM t WHERE nc > 'bb'"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void BinaryColumn_StaysCaseSensitive()
    {
        var db = Open();
        try
        {
            Seed(db);
            // `name` declares no collation → BINARY: an upper-case literal matches nothing.
            Assert.Empty(Ids(db, "SELECT id FROM t WHERE name = 'ALPHA'"));
            Assert.Equal(new[] { 1 }, Ids(db, "SELECT id FROM t WHERE name = 'alpha'"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void NoCaseColumn_OrderBy_SortsCaseInsensitively()
    {
        var db = Open();
        try
        {
            Seed(db);
            // OrdinalIgnoreCase: aaa < bb < Dddd → ids 3, 1, 2 (ordinal would put Dddd first: 2, 3, 1).
            Assert.Equal(new[] { 3, 1, 2 }, Ids(db, "SELECT id FROM t ORDER BY nc"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void RTrimColumn_WhereEquality_IgnoresTrailingWhitespace_AndSurvivesReopen()
    {
        var db = Open();
        try
        {
            db.ExecuteSQL("CREATE TABLE r (id INTEGER PRIMARY KEY, rc TEXT COLLATE RTRIM, bin TEXT)");
            db.ExecuteSQL("INSERT INTO r VALUES (1, 'abc  ', 'abc  ')");
            db.ExecuteSQL("INSERT INTO r VALUES (2, 'abc', 'abc')");
        }
        finally { (db as IDisposable)?.Dispose(); }

        db = Open();
        try
        {
            // RTRIM: the trailing blanks do not count, so both rows equal 'abc'.
            Assert.Equal(new[] { 1, 2 }, Ids(db, "SELECT id FROM r WHERE rc = 'abc'"));
            // The undeclared column stays BINARY and distinguishes them.
            Assert.Equal(new[] { 2 }, Ids(db, "SELECT id FROM r WHERE bin = 'abc'"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void RTrimColumn_OrderBy_TreatsTrailingWhitespaceAsEqual()
    {
        var db = Open();
        try
        {
            db.ExecuteSQL("CREATE TABLE r (id INTEGER PRIMARY KEY, rc TEXT COLLATE RTRIM)");
            // Insertion order makes the tie visible: RTRIM sorts 'a ' and 'a' equal, so the second key decides
            // (ids 1, 2); ordinal BINARY would sort 'a' before 'a ' and answer 2, 1.
            db.ExecuteSQL("INSERT INTO r VALUES (1, 'a ')");
            db.ExecuteSQL("INSERT INTO r VALUES (2, 'a')");
            Assert.Equal(new[] { 1, 2 }, Ids(db, "SELECT id FROM r ORDER BY rc, id"));
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
