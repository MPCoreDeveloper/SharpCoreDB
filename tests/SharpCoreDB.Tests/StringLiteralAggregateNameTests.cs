// <copyright file="StringLiteralAggregateNameTests.cs" company="MPCoreDeveloper">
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
/// A select list whose string literal holds an aggregate name or a parenthesis ('sum(', 'count(*)', 'max(') answers a row
/// per table row, as SQLite does. The routing looked for "SUM(" and the others in the raw text, so the aggregate path
/// answered one row, and the search for the main FROM counted the literal's parenthesis and found no table.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class StringLiteralAggregateNameTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public StringLiteralAggregateNameTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_StringLiteralAggregateNameTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_StringLiteralAggregateNameTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT id, 'sum(' || name FROM a ORDER BY id", ["1|sum(x", "2|sum(y", "3|sum(z"]),
        ("SELECT id, 'count(*)' AS c FROM a ORDER BY id", ["1|count(*)", "2|count(*)", "3|count(*)"]),
        ("SELECT 'max(' || name || ')' FROM a ORDER BY id", ["max(x)", "max(y)", "max(z)"]),
        ("SELECT 'min(a)', 'avg(x)', id FROM a WHERE id > 1 ORDER BY id", ["min(a)|avg(x)|2", "min(a)|avg(x)|3"]),
        ("SELECT name || ' it''s sum(' FROM a ORDER BY id", ["x it's sum(", "y it's sum(", "z it's sum("]),
        ("SELECT 'sum(', SUM(id) FROM a", ["sum(|6"]),
        ("SELECT COUNT(*), 'count(' FROM a", ["3|count("]),
        ("SELECT id, 'total(' FROM a WHERE name = 'y'", ["2|total("]),
        ("SELECT id FROM a WHERE name <> 'sum(' ORDER BY id", ["1", "2", "3"]),
        ("SELECT id, 'MAX(1,2)' FROM a ORDER BY id", ["1|MAX(1,2)", "2|MAX(1,2)", "3|MAX(1,2)"]),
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
    public void ExecuteQuery_StringLiteralHoldingAggregateName_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
