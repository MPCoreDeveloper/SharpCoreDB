// <copyright file="JoinClauseBoundaryTests.cs" company="MPCoreDeveloper">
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
/// The clauses of a JOIN statement end where SQLite ends them, on directory and single-file storage. The join path found
/// WHERE, ORDER BY and LIMIT by a plain word search, so a keyword inside a string literal counted:
/// <c>WHERE b.v = 'ORDER'</c> ended the WHERE at the quote and matched no row, <c>WHERE b.v = 'LIMIT 1'</c> failed with
/// "Invalid LIMIT clause", and <c>ON … AND b.v = 'LIMIT 1'</c> cut the ON clause short. Each expected answer is SQLite
/// 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q').
/// </summary>
public sealed class JoinClauseBoundaryTests : IDisposable
{
    private const string Select = "SELECT a.id, b.v FROM a ";

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public JoinClauseBoundaryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinBoundary_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinBoundary_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Tail, string[] Rows)[] Statements =
    [
        ("JOIN b ON a.id = b.aid WHERE b.v = 'ORDER' ORDER BY a.id", ["1|ORDER"]),
        ("JOIN b ON a.id = b.aid WHERE b.v = 'LIMIT 1'", ["2|LIMIT 1"]),
        ("JOIN b ON a.id = b.aid where b.v = 'ORDER' order by a.id limit 5", ["1|ORDER"]),
        ("JOIN b ON a.id = b.aid WHERE b.v = 'GROUP BY'", ["3|GROUP BY"]),
        ("JOIN b ON a.id = b.aid AND b.v = 'LIMIT 1' WHERE a.id = 2", ["2|LIMIT 1"]),
        ("JOIN b ON a.id = b.aid AND b.v = 'ORDER' ORDER BY a.id", ["1|ORDER"]),
        ("LEFT JOIN b ON a.id = b.aid AND b.v = 'GROUP BY' ORDER BY a.id", ["1|NULL", "2|NULL", "3|GROUP BY"]),
        ("JOIN b ON a.id = b.aid WHERE b.v <> 'it''s ORDER' ORDER BY b.v LIMIT 2", ["3|GROUP BY", "2|LIMIT 1"]),
        ("JOIN b ON a.id = b.aid WHERE b.v <> 'p)' ORDER BY b.v DESC LIMIT 1 OFFSET 1", ["1|p"]),
        ("INNER JOIN b ON a.id = b.aid LEFT JOIN a AS c ON c.id = b.aid WHERE b.v = 'LIMIT 1'", ["2|LIMIT 1"]),
        ("JOIN b ON a.id = b.aid WHERE a.name = 'x' ORDER BY b.v LIMIT 1", ["1|ORDER"]),
        ("JOIN b ON a.id = b.aid ORDER BY b.v LIMIT 2", ["3|GROUP BY", "2|LIMIT 1"]),
        ("JOIN b ON a.id = b.aid WHERE a.id = 3 ORDER BY b.v DESC", ["3|q", "3|GROUP BY"]),
    ];

    public static TheoryData<string, string[], bool> StatementsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, string[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (tail, rows) in Statements)
                {
                    data.Add(tail, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatementsOnBothStorages))]
    public void ExecuteQuery_JoinWithKeywordInLiteral_EndsClausesAsSqlite(string tail, string[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery(Select + tail);

            Assert.Equal(expected, rows.Select(static r => $"{Text(r["id"])}|{Text(r["v"])}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) => value is null or DBNull ? "NULL" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;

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
