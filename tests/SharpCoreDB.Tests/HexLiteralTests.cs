// <copyright file="HexLiteralTests.cs" company="MPCoreDeveloper">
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
/// A hexadecimal integer literal (0x10, 0XFF, -0x1, 0xFFFFFFFFFFFFFFFF) is a 64-bit two's-complement integer, as SQLite
/// reads it, in a select list with or without FROM, in an expression and in a WHERE. It was answered as its own text, and a
/// WHERE comparing with one matched nothing.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class HexLiteralTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public HexLiteralTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_HexLiteralTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_HexLiteralTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id, -5, +2, 1.5, 'it''s', 0x10, NULL FROM a JOIN b ON a.id = b.aid WHERE b.v = 'p'", ["1|-5|2|1.5|it's|16|NULL"]),
        ("SELECT id, 0x10 FROM a ORDER BY id", ["1|16", "2|16", "3|16"]),
        ("SELECT 0x10, 0XFF, 0x7FFFFFFFFFFFFFFF, 0xFFFFFFFFFFFFFFFF", ["16|255|9223372036854775807|-1"]),
        ("SELECT id + 0x10, id * 0xA FROM a ORDER BY id", ["17|10", "18|20", "19|30"]),
        ("SELECT id FROM a WHERE id = 0x2", ["2"]),
        ("SELECT id FROM a WHERE id < 0x3 ORDER BY id", ["1", "2"]),
        ("SELECT typeof(0x10), -0x10", ["integer|-16"]),
        ("SELECT id, '0x10' FROM a WHERE id = 1", ["1|0x10"]),
        ("SELECT COUNT(*) FROM a WHERE id IN (0x1, 0x3)", ["2"]),
        ("SELECT id, iif(id = 0x1, 'one', 'other') FROM a ORDER BY id", ["1|one", "2|other", "3|other"]),
        ("SELECT -0xFFFFFFFFFFFFFFFF, -0x1, +0x2", ["1|-1|2"]),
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
    public void ExecuteQuery_HexLiteral_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
