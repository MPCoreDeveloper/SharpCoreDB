// <copyright file="SelectConditionValueTests.cs" company="MPCoreDeveloper">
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
/// A condition used as a value (IS, IS NOT, BETWEEN, LIKE, IN, NOT, AND, OR) answers 1, 0 or NULL as SQLite does, in a
/// select list, inside parentheses and as a function argument, on single-table and join queries and on directory and
/// single-file storage. The scalar evaluator read none of them as a value, so <c>SELECT name IS NULL</c> failed, and
/// <c>SELECT id BETWEEN 2 AND 3</c> or <c>SELECT b.v IS NULL</c> on a join answered NULL. Each expected answer is
/// SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'),
/// (3, 'q').
/// </summary>
public sealed class SelectConditionValueTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SelectConditionValueTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectConditionValue_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SelectConditionValue_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id, name IS NULL, name IS NOT NULL FROM a ORDER BY id", ["1|0|1", "2|0|1", "3|0|1"]),
        ("SELECT id, id BETWEEN 2 AND 3, id NOT BETWEEN 2 AND 3 FROM a ORDER BY id", ["1|0|1", "2|1|0", "3|1|0"]),
        ("SELECT id, name LIKE 'y%', name NOT LIKE 'y%' FROM a ORDER BY id", ["1|0|1", "2|1|0", "3|0|1"]),
        ("SELECT id, id IN (1, 3), id NOT IN (1, 3), id IN (1, NULL) FROM a ORDER BY id", ["1|1|0|1", "2|0|1|NULL", "3|1|0|NULL"]),
        ("SELECT id, id > 1 AND name <> 'z', id = 1 OR name = 'z', NOT id = 2 FROM a ORDER BY id", ["1|0|1|1", "2|1|0|0", "3|0|1|1"]),
        ("SELECT id, (name IS NULL) + 1, iif(id BETWEEN 1 AND 2, 'lo', 'hi') FROM a ORDER BY id", ["1|1|lo", "2|1|lo", "3|1|hi"]),
        ("SELECT id, id IS 2, NULL IS NULL, NULL BETWEEN 1 AND 2, NULL LIKE 'x' FROM a ORDER BY id", ["1|0|1|NULL|NULL", "2|1|1|NULL|NULL", "3|0|1|NULL|NULL"]),
        ("SELECT id, name IS NULL AS missing FROM a ORDER BY id", ["1|0", "2|0", "3|0"]),
        ("SELECT id, aid FROM a JOIN b ON a.id = b.aid WHERE b.v LIKE 'p' ORDER BY id", ["1|1"]),
        ("SELECT a.id, b.v IS NULL FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' ORDER BY a.id", ["1|0", "2|1", "3|1"]),
        ("SELECT a.id, b.v LIKE '%R%', a.id BETWEEN 2 AND 3 FROM a JOIN b ON a.id = b.aid ORDER BY b.v", ["3|1|1", "2|0|1", "1|1|0", "1|0|0", "3|0|1"]),
        ("SELECT aid, v, v IN ('p', 'q') AS pq FROM b ORDER BY v", ["3|GROUP BY|0", "2|LIMIT 1|0", "1|ORDER|0", "1|p|1", "3|q|1"]),
        ("SELECT COUNT(*) FROM a WHERE (name IS NULL) = 0", ["3"]),
        ("SELECT id FROM a WHERE id BETWEEN 1 AND 2 AND name LIKE '%' ORDER BY id", ["1", "2"]),
        ("SELECT id, CASE WHEN name IS NULL THEN 'none' ELSE name END FROM a ORDER BY id", ["1|x", "2|y", "3|z"]),
        ("SELECT id, coalesce(name LIKE 'x', 9), typeof(id IS NULL) FROM a ORDER BY id", ["1|1|integer", "2|0|integer", "3|0|integer"]),
        ("SELECT id, NOT (id IN (2)) FROM a ORDER BY id", ["1|1", "2|0", "3|1"]),
        ("SELECT id, 'a' IS 'a', 'it''s IS' FROM a ORDER BY id", ["1|1|it's IS", "2|1|it's IS", "3|1|it's IS"]),
        ("SELECT id, name || ' AND x' FROM a ORDER BY id", ["1|x AND x", "2|y AND x", "3|z AND x"]),
        ("SELECT id, name, 1 FROM a WHERE name IN ('x', 'z') OR id IS NULL ORDER BY id", ["1|x|1", "3|z|1"]),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, rows) in Statements)
                {
                    data.Add(sql, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteQuery_ConditionAsValue_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(static r => string.Join("|", r.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_ConditionAsValue_IsAnIntegerNamedByItsText(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var row = Assert.Single(db.ExecuteQuery("SELECT name IS NULL, id BETWEEN 1 AND 2 AS low FROM a WHERE id = 1"));

            Assert.Equal(["name IS NULL", "low"], row.Keys);
            Assert.Equal(0L, Assert.IsType<long>(row["name IS NULL"]));
            Assert.Equal(1L, Assert.IsType<long>(row["low"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO a VALUES (2, 'y')");
        db.ExecuteSQL("INSERT INTO a VALUES (3, 'z')");
        db.ExecuteSQL("CREATE TABLE b (aid INTEGER, v TEXT)");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'ORDER')");
        db.ExecuteSQL("INSERT INTO b VALUES (1, 'p')");
        db.ExecuteSQL("INSERT INTO b VALUES (2, 'LIMIT 1')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'GROUP BY')");
        db.ExecuteSQL("INSERT INTO b VALUES (3, 'q')");
        return db;
    }
}
