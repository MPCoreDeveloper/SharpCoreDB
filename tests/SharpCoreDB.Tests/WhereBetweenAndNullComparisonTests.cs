// <copyright file="WhereBetweenAndNullComparisonTests.cs" company="MPCoreDeveloper">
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
/// <c>BETWEEN</c> and comparisons with <c>NULL</c> in a single-table WHERE, on directory and single-file storage. Both
/// went to the storages' own "column op value" readers. In directory storage <c>id &lt;&gt; NULL</c>,
/// <c>id &lt;= NULL</c> and <c>NOT id = NULL</c> kept every row (so an UPDATE with one changed every row),
/// <c>NOT BETWEEN</c> kept or dropped the wrong rows (so a DELETE with one deleted every row), and a NULL bound was
/// read as a value. A single file refused <c>NOT BETWEEN</c>, BETWEEN beside AND, and <c>LIKE NULL</c>. Each expected
/// answer is SQLite 3.53's over the rows (1, 'ab', 1.5), (3, NULL, NULL) and (7, 'Cd', 2.0).
/// </summary>
public sealed class WhereBetweenAndNullComparisonTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WhereBetweenAndNullComparisonTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_BetweenNull_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_BetweenNull_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string Condition, long[] Ids)[] Conditions =
    [
        ("id BETWEEN 2 AND 7", [3, 7]),
        ("id NOT BETWEEN 2 AND 5", [1, 7]),
        ("NOT id BETWEEN 2 AND 5", [1, 7]),
        ("NOT (id BETWEEN 2 AND 5)", [1, 7]),
        ("name NOT BETWEEN 'a' AND 'b'", [7]),
        ("score NOT BETWEEN 0 AND 1", [1, 7]),
        ("id BETWEEN 2 AND 7 AND name IS NOT NULL", [7]),
        ("id BETWEEN 2 AND 5 OR id = 1", [1, 3]),
        ("id BETWEEN NULL AND 5", []),
        ("id BETWEEN 5 AND NULL", []),
        ("id NOT BETWEEN 5 AND NULL", [1, 3]),
        ("id NOT BETWEEN NULL AND 5", [7]),
        ("id >= NULL", []),
        ("id <= NULL", []),
        ("id < NULL", []),
        ("id <> NULL", []),
        ("id != NULL", []),
        ("NULL = id", []),
        ("name <> NULL", []),
        ("name LIKE NULL", []),
        ("NOT id = NULL", []),
        ("NOT (id <> NULL)", []),
        ("NOT upper(name) = 'AB'", [7]),
        ("id = 1 OR id = NULL", [1]),
        ("name IS NULL", [3]),
        ("name IS NOT NULL", [1, 7]),
        ("NOT id = 1", [3, 7]),
    ];

    public static TheoryData<string, long[], bool> ConditionsOnBothStorages
    {
        get
        {
            var data = new TheoryData<string, long[], bool>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var (condition, ids) in Conditions)
                {
                    data.Add(condition, ids, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ConditionsOnBothStorages))]
    public void ExecuteQuery_BetweenOrNullComparison_FiltersAsSqlite(string condition, long[] expected, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT id FROM t WHERE {condition} ORDER BY id");

            Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_CountStarWithBetweenOrNullComparison_CountsMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(0L, Count(db, "SELECT COUNT(*) FROM t WHERE id <> NULL"));
            Assert.Equal(2L, Count(db, "SELECT COUNT(*) FROM t WHERE id NOT BETWEEN 2 AND 5"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSQL_UpdateAndDeleteWithBetweenOrNullComparison_ChangeOnlyTheMatches(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("UPDATE t SET name = 'z' WHERE id <> NULL");
            db.ExecuteSQL("DELETE FROM t WHERE id NOT BETWEEN 2 AND 5");

            var rows = db.ExecuteQuery("SELECT id, name FROM t ORDER BY id");

            var row = Assert.Single(rows);
            Assert.Equal(3L, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
            Assert.True(row["name"] is null or DBNull);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static long Count(IDatabase db, string sql)
        => Convert.ToInt64(Assert.Single(db.ExecuteQuery(sql)).Values.Single(), CultureInfo.InvariantCulture);

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT, score REAL)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab', 1.5)");
        db.ExecuteSQL("INSERT INTO t VALUES (3, NULL, NULL)");
        db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd', 2.0)");
        return db;
    }
}
