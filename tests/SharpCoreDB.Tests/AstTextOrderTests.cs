// <copyright file="AstTextOrderTests.cs" company="MPCoreDeveloper">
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
/// The AST path (statements with a subquery or parameters, and set operations) orders, compares and takes MIN/MAX of text
/// as SQLite's BINARY collation does: by code point, uppercase before lowercase, after NULL and numbers. It compared text
/// without case, so ORDER BY put 'p' before 'X'.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class AstTextOrderTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AstTextOrderTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstTextOrderTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstTextOrderTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT upper(name) FROM a UNION SELECT v FROM b ORDER BY 1", ["GROUP BY", "LIMIT 1", "ORDER", "X", "Y", "Z", "p", "q"]),
        ("SELECT v FROM b WHERE aid IN (SELECT id FROM a) ORDER BY v", ["GROUP BY", "LIMIT 1", "ORDER", "p", "q"]),
        ("SELECT v FROM b WHERE aid IN (SELECT id FROM a) ORDER BY v DESC", ["q", "p", "ORDER", "LIMIT 1", "GROUP BY"]),
        ("SELECT name FROM a UNION ALL SELECT upper(name) FROM a ORDER BY 1", ["X", "Y", "Z", "x", "y", "z"]),
        ("SELECT v FROM b WHERE aid IN (SELECT id FROM a) AND v > 'P' ORDER BY v", ["p", "q"]),
        ("SELECT v FROM b WHERE aid IN (SELECT id FROM a) AND v < 'p' ORDER BY v", ["GROUP BY", "LIMIT 1", "ORDER"]),
        ("SELECT aid, MIN(v), MAX(v) FROM b WHERE aid IN (SELECT id FROM a) GROUP BY aid ORDER BY aid", ["1|ORDER|p", "2|LIMIT 1|LIMIT 1", "3|GROUP BY|q"]),
        ("SELECT aid FROM b WHERE aid IN (SELECT id FROM a) AND aid > '1' ORDER BY aid", ["2", "3", "3"]),
        ("SELECT 'a' UNION SELECT 'B' UNION SELECT 'c' UNION SELECT 2 UNION SELECT NULL ORDER BY 1", ["NULL", "2", "B", "a", "c"]),
        ("SELECT v FROM b WHERE aid IN (SELECT id FROM a) ORDER BY upper(v), v", ["GROUP BY", "LIMIT 1", "ORDER", "p", "q"]),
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
    public void ExecuteQuery_AstPathTextOrder_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
