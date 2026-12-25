// <copyright file="SqlAggregateOrderByTests.cs" company="MPCoreDeveloper">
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
/// SQLite compatibility for a grouped query's ORDER BY key suffixes — <c>NULLS FIRST|LAST</c>, <c>ASC|DESC</c> and
/// <c>COLLATE</c>. Found by <c>SqliteGeneratedOracleTests</c> (seed 1): <c>GROUP BY a ORDER BY a NULLS LAST</c> threw
/// <c>ORDER BY term is not supported: a NULLS LAST</c> on both layouts while SQLite answered the rows, and the DESC
/// keys placed NULLs on the wrong side. Each expected answer was taken from live SQLite over the fixture below, on
/// directory and single-file storage.
/// </summary>
public sealed class SqlAggregateOrderByTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqlAggregateOrderByTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SqlAggregateOrderBy_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SqlAggregateOrderBy_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE t (a INTEGER, b TEXT, c INTEGER)",
        "INSERT INTO t VALUES (-2, 'b', 1)",
        "INSERT INTO t VALUES (3, 'a', 2)",
        "INSERT INTO t VALUES (NULL, 'B', 3)",
        "INSERT INTO t VALUES (3, 'a', 4)",
        "INSERT INTO t VALUES (1, 'b', 5)",
        "INSERT INTO t VALUES (NULL, 'A', 6)",
    ];

    private static readonly (string Sql, string[] Rows)[] Statements =
    [
        ("SELECT a, count(*) AS n FROM t GROUP BY a ORDER BY a NULLS LAST", ["-2|1", "1|1", "3|2", "NULL|2"]),
        ("SELECT a, count(*) AS n FROM t GROUP BY a ORDER BY a NULLS FIRST", ["NULL|2", "-2|1", "1|1", "3|2"]),
        ("SELECT a, count(*) AS n FROM t GROUP BY a ORDER BY a DESC", ["3|2", "1|1", "-2|1", "NULL|2"]),
        ("SELECT a, count(*) AS n FROM t GROUP BY a ORDER BY a DESC NULLS FIRST", ["NULL|2", "3|2", "1|1", "-2|1"]),
        ("SELECT a AS k, count(*) AS n FROM t GROUP BY a ORDER BY k NULLS LAST", ["-2|1", "1|1", "3|2", "NULL|2"]),
        ("SELECT a, count(*) AS n FROM t GROUP BY a ORDER BY 1 DESC NULLS FIRST", ["NULL|2", "3|2", "1|1", "-2|1"]),
        ("SELECT b, count(*) AS n FROM t GROUP BY b ORDER BY b COLLATE NOCASE, b", ["A|1", "a|2", "B|1", "b|2"]),
        ("SELECT a, sum(c) AS s FROM t GROUP BY a ORDER BY sum(c) DESC NULLS LAST", ["NULL|9", "3|6", "1|5", "-2|1"]),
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
    public void ExecuteQuery_GroupedOrderBySuffixes_SortsLikeSqlite(string sql, string[] expected, bool singleFile)
    {
        var database = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            foreach (var statement in Fixture)
            {
                database.ExecuteSQL(statement);
            }

            var rows = database.ExecuteQuery(sql);

            Assert.Equal(expected, rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
