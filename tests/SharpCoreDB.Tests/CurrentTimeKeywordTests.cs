// <copyright file="CurrentTimeKeywordTests.cs" company="MPCoreDeveloper">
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
/// <c>CURRENT_TIMESTAMP</c>, <c>CURRENT_DATE</c> and <c>CURRENT_TIME</c> answer in a select list with a FROM, as they
/// did without one. The projection told an expression from a column by its characters, and these keywords have none
/// of them, so they were read as columns: "no such column: current_timestamp". SQLite answers each as UTC text,
/// <c>YYYY-MM-DD HH:MM:SS</c>, <c>YYYY-MM-DD</c> and <c>HH:MM:SS</c>.
/// </summary>
public sealed class CurrentTimeKeywordTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public CurrentTimeKeywordTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CurTime_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_CurTime_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string, bool> Keywords => new()
    {
        { "current_timestamp", "yyyy-MM-dd HH:mm:ss", false },
        { "CURRENT_DATE", "yyyy-MM-dd", false },
        { "current_time", "HH:mm:ss", false },
        { "current_timestamp", "yyyy-MM-dd HH:mm:ss", true },
        { "CURRENT_DATE", "yyyy-MM-dd", true },
        { "current_time", "HH:mm:ss", true },
    };

    [Theory]
    [MemberData(nameof(Keywords))]
    public void ExecuteQuery_KeywordWithFrom_AnswersUtcText(string keyword, string format, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery($"SELECT {keyword} FROM t ORDER BY id");

            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => AssertUtcNow(format, Assert.Single(row, c => c.Key == keyword).Value));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_KeywordWithAliasBesideColumns_ProjectsTheSelectList()
    {
        var db = Open(singleFile: false);
        try
        {
            var row = Assert.Single(db.ExecuteQuery("SELECT id, current_date AS d, name FROM t WHERE id = 1"));

            Assert.Equal(["id", "d", "name"], row.Keys);
            Assert.Equal(1L, Convert.ToInt64(row["id"], CultureInfo.InvariantCulture));
            AssertUtcNow("yyyy-MM-dd", row["d"]);
            Assert.Equal("ab", row["name"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_KeywordInJoin_AnswersUtcText()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE u (id INTEGER, t_id INTEGER)");
            db.ExecuteSQL("INSERT INTO u VALUES (10, 1)");

            var row = Assert.Single(db.ExecuteQuery("SELECT u.id, current_date AS d FROM t JOIN u ON u.t_id = t.id"));

            AssertUtcNow("yyyy-MM-dd", row["d"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_KeywordOnAstPath_AnswersUtcText()
    {
        var db = Open(singleFile: false);
        try
        {
            var row = Assert.Single(db.ExecuteQuery(
                "SELECT current_date AS d FROM t WHERE id = 1 AND EXISTS (SELECT 1 FROM t)"));

            AssertUtcNow("yyyy-MM-dd", row["d"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_KeywordInWhere_FiltersRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var rows = db.ExecuteQuery("SELECT id FROM t WHERE current_date > '2000-01-01' ORDER BY id");

            Assert.Equal([1L, 2L], rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteQuery_ColumnNamedLikeAKeywordPrefix_IsStillAColumn()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE c (current_total INTEGER)");
            db.ExecuteSQL("INSERT INTO c VALUES (7)");

            var row = Assert.Single(db.ExecuteQuery("SELECT current_total FROM c"));

            Assert.Equal(7L, Convert.ToInt64(Assert.Single(row).Value, CultureInfo.InvariantCulture));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The value is text in <paramref name="format"/> and within a minute of now in UTC (the test may cross a second).
    /// </summary>
    private static void AssertUtcNow(string format, object? value)
    {
        var text = Assert.IsType<string>(value);
        var parsed = DateTime.ParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var now = DateTime.UtcNow;
        var expected = format switch
        {
            "yyyy-MM-dd" => now.Date,
            "HH:mm:ss" => parsed.Date + now.TimeOfDay,
            _ => now,
        };

        Assert.True(Math.Abs((parsed - expected).TotalMinutes) < 1 || (format == "yyyy-MM-dd" && Math.Abs((parsed - expected).TotalDays) <= 1),
            $"{text} is not now in UTC ({now:O})");
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'cd')");
        return db;
    }
}
