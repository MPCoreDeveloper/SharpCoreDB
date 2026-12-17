// <copyright file="WhereInNullTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>IN</c> and <c>NOT IN</c> with a NULL in a single-table WHERE, on directory and single-file storage. A NULL item in
/// the list was read as the text 'NULL', so <c>id NOT IN (1, NULL)</c> kept rows 3 and 7 (and a DELETE with it deleted
/// them), and <c>NOT name IN ('ab')</c> negated a plain "no match" for the row whose name is NULL and kept it. SQLite
/// answers UNKNOWN in each case and leaves the row out. Each expected answer is SQLite 3.53's over the rows (1, 'ab'),
/// (3, NULL) and (7, 'Cd').
/// </summary>
public sealed class WhereInNullTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WhereInNullTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_InNull_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_InNull_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Condition, long[] Ids)[] Conditions =
    [
        ("id NOT IN (1, NULL)", []),
        ("id NOT IN (1, null)", []),
        ("id NOT IN (NULL)", []),
        ("t.id NOT IN (1, NULL)", []),
        ("name NOT IN ('ab', NULL)", []),
        ("id NOT IN (VALUES (3), (NULL))", []),
        ("NOT id IN (1, NULL)", []),
        ("NOT name IN ('ab')", [7]),
        ("NOT (name IN ('ab'))", [7]),
        ("NOT name NOT IN ('ab')", [1]),
        ("NOT id NOT IN (1, NULL)", [1]),
        ("NOT (name IN ('ab') OR id = 3)", [7]),
        ("id IN (1, NULL)", [1]),
        ("id IN (NULL)", []),
        ("id IN (VALUES (1), (NULL))", [1]),
        ("name NOT IN ('ab')", [7]),
        ("name NOT IN ('ab') OR id = 3", [3, 7]),
        ("NOT id IN (1)", [3, 7]),
        ("id NOT IN (3, 7)", [1]),
        ("name IN ('NULL')", []),
        ("name NOT IN ('NULL')", [1, 7]),
        ("(id, name) IN (VALUES (1, 'ab'))", [1]),
    ];

    public static TheoryData<string, long[], bool> ConditionsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, long[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (condition, ids) in Conditions)
                {
                    data.Add(condition, ids, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ConditionsOnBothStorages))]
    public void ExecuteQuery_InWithNull_FiltersAsSqlite(string condition, long[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT id FROM t WHERE {condition} ORDER BY id");

            Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_CountStarWithInAndNull_CountsMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(0L, Count(db, "SELECT COUNT(*) FROM t WHERE id NOT IN (1, NULL)"));
            Assert.Equal(1L, Count(db, "SELECT COUNT(*) FROM t WHERE NOT name IN ('ab')"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSQL_UpdateAndDeleteWithInAndNull_ChangeOnlyTheMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("DELETE FROM t WHERE id NOT IN (1, NULL)");
            db.ExecuteSQL("UPDATE t SET name = 'z' WHERE NOT name IN ('ab')");

            var rows = db.ExecuteQuery("SELECT id, name FROM t ORDER BY id");

            Assert.Equal([1L, 3L, 7L], rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
            Assert.Equal("ab", rows[0]["name"]);
            Assert.True(rows[1]["name"] is null or DBNull);
            Assert.Equal("z", rows[2]["name"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static long Count(IDatabase db, string sql)
        => Convert.ToInt64(Assert.Single(db.ExecuteQuery(sql)).Values.Single(), CultureInfo.InvariantCulture);

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, NULL)");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd')");
        return db;
    }
}
