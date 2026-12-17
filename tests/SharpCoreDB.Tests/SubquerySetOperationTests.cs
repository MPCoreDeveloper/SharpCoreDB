// <copyright file="SubquerySetOperationTests.cs" company="MPCoreDeveloper">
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
/// A set operation inside a subquery's parentheses (FROM, IN, a scalar subquery, EXISTS) answers as SQLite does, correlated
/// or not. The parser read one SELECT there and refused the UNION, INTERSECT or EXCEPT that followed.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class SubquerySetOperationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SubquerySetOperationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SubquerySetOperationTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SubquerySetOperationTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT COUNT(*) FROM (SELECT aid FROM b UNION SELECT id FROM a)", ["3"]),
        ("SELECT id FROM a WHERE id IN (SELECT aid FROM b UNION SELECT 9) ORDER BY id", ["1", "2", "3"]),
        ("SELECT id FROM a WHERE id NOT IN (SELECT aid FROM b WHERE aid > 1 UNION SELECT 3) ORDER BY id", ["1"]),
        ("SELECT * FROM (SELECT aid AS k FROM b UNION SELECT id FROM a) ORDER BY k", ["1", "2", "3"]),
        ("SELECT t.k FROM (SELECT aid AS k FROM b EXCEPT SELECT 2) t ORDER BY t.k DESC", ["3", "1"]),
        ("SELECT id, (SELECT MAX(x) FROM (SELECT aid AS x FROM b UNION ALL SELECT 7)) FROM a ORDER BY id", ["1|7", "2|7", "3|7"]),
        ("SELECT id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE aid = id UNION SELECT 1 FROM b WHERE 0) ORDER BY id", ["1", "2", "3"]),
        ("SELECT id FROM a WHERE id IN (SELECT aid FROM b INTERSECT SELECT id FROM a WHERE id < 3) ORDER BY id", ["1", "2"]),
        ("SELECT k, COUNT(*) FROM (SELECT aid AS k FROM b UNION ALL SELECT id FROM a) GROUP BY k ORDER BY k", ["1|3", "2|2", "3|3"]),
        ("SELECT id FROM a WHERE id IN (SELECT aid FROM b UNION SELECT id FROM a UNION SELECT 9) ORDER BY id", ["1", "2", "3"]),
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
    public void ExecuteQuery_SetOperationInSubquery_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
