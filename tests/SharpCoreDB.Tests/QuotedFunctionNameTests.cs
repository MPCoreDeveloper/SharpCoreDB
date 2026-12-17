// <copyright file="QuotedFunctionNameTests.cs" company="MPCoreDeveloper">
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
/// A quoted function name ("COUNT"(*), [SUM](aid), `upper`(name)) is a call, as SQLite reads it, on the single-table,
/// aggregate, join and subquery paths. The quoted word was read as a column, so an aggregate was never computed, a scalar
/// call returned the raw rows, and a join or subquery refused the call as trailing content.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class QuotedFunctionNameTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public QuotedFunctionNameTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_QuotedFunctionNameTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_QuotedFunctionNameTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT aid, \"COUNT\"(*) FROM b GROUP BY aid ORDER BY aid", ["1|2", "2|1", "3|2"]),
        ("SELECT \"count\"(*) FROM b", ["5"]),
        ("SELECT [SUM](aid), `MAX`(aid) FROM b", ["10|3"]),
        ("SELECT aid, \"COUNT\"(*) AS n FROM b GROUP BY aid HAVING \"COUNT\"(*) > 1 ORDER BY aid", ["1|2", "3|2"]),
        ("SELECT \"upper\"(name), \"length\"(name) FROM a ORDER BY id", ["X|1", "Y|1", "Z|1"]),
        ("SELECT a.id, \"COUNT\"(b.v) FROM a JOIN b ON a.id = b.aid GROUP BY a.id ORDER BY a.id", ["1|2", "2|1", "3|2"]),
        ("SELECT \"COUNT\" FROM (SELECT 1 AS \"COUNT\")", ["1"]),
        ("SELECT id, \"name\" FROM a WHERE \"id\" = 2", ["2|y"]),
        ("SELECT \"avg\"(id), \"total\"(id) FROM a", ["2|6"]),
        ("SELECT id FROM a WHERE \"length\"(name) = 1 AND id IN (SELECT \"max\"(aid) FROM b)", ["3"]),
        ("SELECT id, '\"COUNT\"(*)' FROM a WHERE id = 1", ["1|\"COUNT\"(*)"]),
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
    public void ExecuteQuery_QuotedFunctionName_CallsFunction(string sql, string[] expected, bool singleFile)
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
