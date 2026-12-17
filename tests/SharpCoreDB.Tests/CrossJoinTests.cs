// <copyright file="CrossJoinTests.cs" company="MPCoreDeveloper">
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
/// A CROSS JOIN, or a JOIN without ON, pairs every row of its two sides, as SQLite does. The join pattern required an ON
/// clause, so such a join matched nothing and the statement answered no row.
/// Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'), (1, 'p'),
/// (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q'), on directory and single-file storage.
/// </summary>
public sealed class CrossJoinTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CrossJoinTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CrossJoinTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CrossJoinTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a.id, b.v FROM a CROSS JOIN b WHERE a.id = 1 AND b.aid = 3 ORDER BY b.v", ["1|GROUP BY", "1|q"]),
        ("SELECT COUNT(*) FROM a CROSS JOIN b", ["15"]),
        ("SELECT a.id, b.aid FROM a CROSS JOIN b ORDER BY a.id, b.aid, b.v LIMIT 4", ["1|1", "1|1", "1|2", "1|3"]),
        ("SELECT x.id, y.v FROM a x CROSS JOIN b y WHERE x.id = y.aid AND y.v = 'q'", ["3|q"]),
        ("SELECT a.id, b.v FROM a JOIN b WHERE a.id = b.aid AND b.v = 'p'", ["1|p"]),
        ("SELECT a.id, c.id FROM a CROSS JOIN a AS c WHERE a.id < c.id ORDER BY a.id, c.id", ["1|2", "1|3", "2|3"]),
        ("SELECT a.id, b.v, c.name FROM a CROSS JOIN b JOIN a c ON c.id = b.aid WHERE a.id = 2 ORDER BY b.v", ["2|GROUP BY|z", "2|LIMIT 1|y", "2|ORDER|x", "2|p|x", "2|q|z"]),
        ("SELECT a.id, b.v FROM a JOIN b ON a.id = b.aid CROSS JOIN a c WHERE c.id = 1 AND b.v = 'p'", ["1|p"]),
        ("SELECT a.id, b.v FROM a INNER JOIN b ON a.id = b.aid WHERE b.v = 'p'", ["1|p"]),
        ("SELECT a.id, b.v FROM a LEFT JOIN b ON a.id = b.aid AND b.v = 'p' ORDER BY a.id", ["1|p", "2|NULL", "3|NULL"]),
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
    public void ExecuteQuery_JoinWithoutOn_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
