// <copyright file="HexLiteralDmlTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A hexadecimal integer literal (0x10, -0x2, 0xFFFFFFFFFFFFFFFF) in an INSERT, UPDATE or DELETE is a 64-bit
/// two's-complement integer, as SQLite reads it: in VALUES, in an INSERT ... SELECT, in a SET expression and in a WHERE,
/// with and without parameters. An INSERT refused 0x10 as an INTEGER, and an UPDATE or DELETE filtering on one changed
/// nothing.
/// Each expected answer is SQLite 3.53's after the statement runs over a (1, 'x'), (2, 'y'), (3, 'z') and
/// h (1, 1, 'a'), (2, 2, 'b'), (3, 3, 'c'), on directory and single-file storage.
/// </summary>
public sealed class HexLiteralDmlTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public HexLiteralDmlTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_HexLiteralDmlTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_HexLiteralDmlTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>The statement, the value of its @n parameter (null: run without parameters) and h's rows after it.</summary>
    private static readonly (string Sql, int? Parameter, string[] Rows)[] Statements =
    [
        ("INSERT INTO h VALUES (0x4, 0x10, '0x10')", null, ["1|1|a", "2|2|b", "3|3|c", "4|16|0x10"]),
        ("INSERT INTO h (id, n, t) VALUES (0x5, -0x2, 'e')", null, ["1|1|a", "2|2|b", "3|3|c", "5|-2|e"]),
        ("INSERT INTO h VALUES (6, 0xFFFFFFFFFFFFFFFF, 'f')", null, ["1|1|a", "2|2|b", "3|3|c", "6|-1|f"]),
        ("INSERT INTO h VALUES (0x7, 0xA, 'g'), (0x8, 0xB, 'h')", null, ["1|1|a", "2|2|b", "3|3|c", "7|10|g", "8|11|h"]),
        ("INSERT INTO h (id, n, t) SELECT id + 0x10, 0x7, name FROM a WHERE id = 0x2", null, ["1|1|a", "2|2|b", "3|3|c", "18|7|y"]),
        ("UPDATE h SET n = 0x20 WHERE id = 0x1", null, ["1|32|a", "2|2|b", "3|3|c"]),
        ("UPDATE h SET n = n + 0x1 WHERE id IN (0x2, 0x3)", null, ["1|1|a", "2|3|b", "3|4|c"]),
        ("UPDATE h SET n = 5 - 0xFFFFFFFFFFFFFFFF WHERE id = 0x3", null, ["1|1|a", "2|2|b", "3|6|c"]),
        ("UPDATE h SET t = '0x1' WHERE n > 0x1", null, ["1|1|a", "2|2|0x1", "3|3|0x1"]),
        ("DELETE FROM h WHERE id = 0x2", null, ["1|1|a", "3|3|c"]),
        ("DELETE FROM h WHERE id IN (0x1, 0x3)", null, ["2|2|b"]),
        ("DELETE FROM h WHERE n < 0x3", null, ["3|3|c"]),
        ("INSERT INTO h VALUES (0x9, @n, 'p')", 9, ["1|1|a", "2|2|b", "3|3|c", "9|9|p"]),
        ("UPDATE h SET n = @n WHERE id = 0x2", 9, ["1|1|a", "2|9|b", "3|3|c"]),
        ("DELETE FROM h WHERE id = 0x1 AND n = @n", 1, ["2|2|b", "3|3|c"]),
    ];

    public static TheoryData<string, int?, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, int?, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (sql, parameter, rows) in Statements)
                {
                    data.Add(sql, parameter, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteSQL_HexLiteralInDml_ChangesRowsAsSqlite(string sql, int? parameter, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            if (parameter is int value)
            {
                db.ExecuteSQL(sql, new Dictionary<string, object?> { ["@n"] = value });
            }
            else
            {
                db.ExecuteSQL(sql);
            }

            var rows = db.ExecuteQuery("SELECT id, n, t FROM h ORDER BY id");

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
        db.ExecuteSQL("CREATE TABLE h (id INTEGER, n INTEGER, t TEXT)");
        db.ExecuteSQL("INSERT INTO h VALUES (1, 1, 'a')");
        db.ExecuteSQL("INSERT INTO h VALUES (2, 2, 'b')");
        db.ExecuteSQL("INSERT INTO h VALUES (3, 3, 'c')");
        return db;
    }
}
