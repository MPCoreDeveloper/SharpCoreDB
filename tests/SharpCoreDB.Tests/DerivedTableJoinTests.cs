// <copyright file="DerivedTableJoinTests.cs" company="MPCoreDeveloper">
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
/// A JOIN whose right-hand source is a derived table (<c>JOIN (SELECT …) AS d</c>) is resolved like a table source:
/// inner and outer joins, ON conditions over the derived alias, <c>SELECT *</c> column order, USING over a derived
/// alias, and chained joins with a derived table on either side. Each expected answer is SQLite 3.49's over
/// a (1, 'a1'), (2, 'a2'), (3, 'a3') and b (1, 1, 'x'), (2, 1, 'y'), (3, 2, 'z'), on directory and single-file storage.
/// </summary>
public sealed class DerivedTableJoinTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public DerivedTableJoinTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_DerivedJoin_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_DerivedJoin_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id, d.total FROM a JOIN (SELECT aid, COUNT(*) AS total FROM b GROUP BY aid) d ON d.aid = a.id ORDER BY a.id", ["1|2", "2|1"]),
        ("SELECT a.id, COALESCE(d.total, 0) AS total FROM a LEFT JOIN (SELECT aid, COUNT(*) AS total FROM b GROUP BY aid) d ON d.aid = a.id ORDER BY a.id", ["1|2", "2|1", "3|0"]),
        ("SELECT a.id, d.v FROM a JOIN (SELECT aid, v FROM b WHERE v <> 'y' ORDER BY id DESC) d ON d.aid = a.id ORDER BY a.id, d.v", ["1|x", "2|z"]),
        ("SELECT a.id, d.v FROM a JOIN (SELECT aid, v FROM b) d ON d.aid = a.id ORDER BY a.id, d.v", ["1|x", "1|y", "2|z"]),
        ("SELECT * FROM a JOIN (SELECT aid, v FROM b WHERE aid = 1) d ON d.aid = a.id ORDER BY d.v", ["1|a1|1|x", "1|a1|1|y"]),
        ("SELECT a.id, d.v FROM a JOIN (SELECT aid AS id, v FROM b) d USING (id) ORDER BY a.id, d.v", ["1|x", "1|y", "2|z"]),
        ("SELECT a.id, e.id, d.v FROM a JOIN (SELECT id FROM a WHERE id <= 2) e ON e.id = a.id JOIN (SELECT aid, v FROM b) d ON d.aid = e.id ORDER BY a.id, d.v", ["1|1|x", "1|1|y", "2|2|z"]),
        ("SELECT a.id, d.v FROM a LEFT JOIN (SELECT aid, v FROM b WHERE aid = 99) d ON d.aid = a.id ORDER BY a.id", ["1|NULL", "2|NULL", "3|NULL"]),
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
    public void ExecuteQuery_JoinOverDerivedTable_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        foreach (var stmt in new[]
        {
            "CREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT)",
            "INSERT INTO a VALUES (1, 'a1')",
            "INSERT INTO a VALUES (2, 'a2')",
            "INSERT INTO a VALUES (3, 'a3')",
            "CREATE TABLE b (id INTEGER PRIMARY KEY, aid INTEGER, v TEXT)",
            "INSERT INTO b VALUES (1, 1, 'x')",
            "INSERT INTO b VALUES (2, 1, 'y')",
            "INSERT INTO b VALUES (3, 2, 'z')",
        })
        {
            db.ExecuteSQL(stmt);
        }

        return db;
    }
}