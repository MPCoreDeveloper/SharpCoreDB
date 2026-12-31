// <copyright file="AggregateQueryTests.cs" company="MPCoreDeveloper">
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
/// A single-table aggregate query answers as SQLite does, on directory and single-file storage. The aggregate path read
/// one call of each of COUNT, SUM, AVG, MAX and MIN into a fixed key and converted every value to decimal: MIN over text
/// failed with a FormatException, MIN(aid), MAX(aid) came back swapped, a second SUM and every alias were dropped,
/// DISTINCT returned no row, SUM, AVG and MAX over no row were 0, GROUP BY read only its first token, and ORDER BY and
/// LIMIT were ignored. Each expected answer is SQLite 3.53's over a (1, 'x'), (2, 'y'), (3, 'z') and b (1, 'ORDER'),
/// (1, 'p'), (2, 'LIMIT 1'), (3, 'GROUP BY'), (3, 'q').
/// </summary>
public sealed class AggregateQueryTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AggregateQueryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggregateQuery_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggregateQuery_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT MIN(v), MAX(v), AVG(aid), SUM(aid) FROM b", ["GROUP BY|q|2|10"]),
        ("SELECT MIN(aid), MAX(aid) FROM b", ["1|3"]),
        ("SELECT COUNT(DISTINCT aid) FROM b", ["3"]),
        ("SELECT COUNT(DISTINCT v) FROM b", ["5"]),
        ("SELECT SUM(DISTINCT aid) FROM b", ["6"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid ORDER BY COUNT(*) DESC, aid LIMIT 2", ["1|2", "3|2"]),
        ("SELECT aid, COUNT(*) AS n FROM b GROUP BY aid HAVING n > 1", ["1|2", "3|2"]),
        ("SELECT aid, COUNT(*) AS n FROM b GROUP BY aid HAVING n > 1 ORDER BY aid DESC", ["3|2", "1|2"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid ORDER BY aid DESC", ["3|2", "2|1", "1|2"]),
        ("SELECT aid, SUM(aid) AS total FROM b GROUP BY aid ORDER BY total DESC, aid", ["3|6", "1|2", "2|2"]),
        ("SELECT aid, COUNT(v), MAX(v) FROM b GROUP BY aid ORDER BY aid", ["1|2|p", "2|1|LIMIT 1", "3|2|q"]),
        ("SELECT SUM(aid) AS s, AVG(aid) AS a FROM b", ["10|2"]),
        ("SELECT SUM(aid), SUM(aid * 2) FROM b", ["10|20"]),
        ("SELECT MAX(v) FROM b WHERE aid > 5", ["NULL"]),
        ("SELECT AVG(aid) FROM b WHERE aid > 5", ["NULL"]),
        ("SELECT SUM(aid) FROM b WHERE aid > 5", ["NULL"]),
        ("SELECT TOTAL(aid) FROM b WHERE aid > 5", ["0"]),
        ("SELECT COUNT(aid) FROM b WHERE aid > 5", ["0"]),
        ("SELECT name, COUNT(*) FROM a GROUP BY name ORDER BY name LIMIT 1 OFFSET 1", ["y|1"]),
        ("SELECT id % 2 AS k, COUNT(*) FROM a GROUP BY id % 2 ORDER BY k", ["0|1", "1|2"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY aid HAVING COUNT(*) > 1 ORDER BY aid", ["1|2", "3|2"]),
        ("SELECT aid, AVG(aid) FROM b GROUP BY aid ORDER BY aid", ["1|1", "2|2", "3|3"]),
        ("SELECT AVG(id) FROM a", ["2"]),
        ("SELECT MAX(name), MIN(name) FROM a", ["z|x"]),
        ("SELECT aid, MIN(v) FROM b GROUP BY aid ORDER BY aid", ["1|ORDER", "2|LIMIT 1", "3|GROUP BY"]),
        ("SELECT aid, GROUP_CONCAT(v) FROM b GROUP BY aid ORDER BY aid", ["1|ORDER,p", "2|LIMIT 1", "3|GROUP BY,q"]),
        ("SELECT COUNT(*), COUNT(v) FROM b", ["5|5"]),
        ("SELECT aid, COUNT(*) FROM b GROUP BY 1 ORDER BY 1 DESC", ["3|2", "2|1", "1|2"]),
        ("SELECT aid AS k, COUNT(*) FROM b GROUP BY k ORDER BY k", ["1|2", "2|1", "3|2"]),
        ("SELECT aid, COUNT(*) AS n FROM b WHERE v <> 'p' GROUP BY aid HAVING COUNT(*) >= 1 AND aid > 1 ORDER BY n DESC, aid", ["3|2", "2|1"]),
        ("SELECT COUNT(*) AS n, SUM(aid) FROM b WHERE aid > 5", ["0|NULL"]),
        ("SELECT MIN(aid), MAX(aid), COUNT(aid), SUM(aid), AVG(aid) FROM b WHERE aid IS NULL", ["NULL|NULL|0|NULL|NULL"]),
        ("SELECT v, COUNT(*) FROM b GROUP BY v ORDER BY COUNT(*) DESC, v LIMIT 3", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1"]),
        ("SELECT UPPER(v), COUNT(*) FROM b GROUP BY UPPER(v) ORDER BY 1", ["GROUP BY|1", "LIMIT 1|1", "ORDER|1", "P|1", "Q|1"]),
        ("SELECT aid, MAX(aid, 2) FROM b ORDER BY aid", ["1|2", "1|2", "2|2", "3|3", "3|3"]),
        ("SELECT MAX(id) - MIN(id) FROM a", ["2"]),
        ("SELECT aid, COUNT(*) * 10 + aid AS score FROM b GROUP BY aid ORDER BY score DESC", ["3|23", "1|21", "2|12"]),
        ("SELECT 'n=' || COUNT(*) FROM b", ["n=5"]),
        ("SELECT COUNT(*) - COUNT(v), MAX(v) || '!' FROM b", ["0|q!"]),
        ("SELECT aid k, COUNT(*) n FROM b GROUP BY aid ORDER BY k", ["1|2", "2|1", "3|2"]),
        ("SELECT v || ' x' AS w, COUNT(*) FROM b GROUP BY w ORDER BY w", ["GROUP BY x|1", "LIMIT 1 x|1", "ORDER x|1", "p x|1", "q x|1"]),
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
    public void ExecuteQuery_AggregateQuery_AnswersAsSqlite(string sql, string[] expected, bool singleFile)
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
    public void ExecuteQuery_AggregateQuery_KeepsItsNamesAndSqliteTypes(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var row = Assert.Single(db.ExecuteQuery("SELECT SUM(aid), SUM(aid * 2), AVG(aid), COUNT(*), COUNT(v) AS n, MIN(v) FROM b"));

            Assert.Equal(["SUM(aid)", "SUM(aid * 2)", "AVG(aid)", "COUNT(*)", "n", "MIN(v)"], row.Keys);
            Assert.Equal(10L, Assert.IsType<long>(row["SUM(aid)"]));
            Assert.Equal(20L, Assert.IsType<long>(row["SUM(aid * 2)"]));
            Assert.Equal(2.0, Assert.IsType<double>(row["AVG(aid)"]));
            Assert.Equal(5L, Assert.IsType<long>(row["COUNT(*)"]));
            Assert.Equal("GROUP BY", row["MIN(v)"]);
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
