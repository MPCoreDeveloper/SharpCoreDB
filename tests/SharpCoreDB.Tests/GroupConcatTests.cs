// <copyright file="GroupConcatTests.cs" company="MPCoreDeveloper">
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
/// Issue #685: <c>group_concat</c> (SQLite) and <c>string_agg</c> (PostgreSQL) were not recognised as aggregates, so
/// the statement answered with the table's raw rows. Each joins the group's values that are not NULL with its
/// separator (SQLite's default is a comma), and is NULL when the group has none.
/// </summary>
public sealed class GroupConcatTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public GroupConcatTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_GroupConcat_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_GroupConcat_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string> Statements => new()
    {
        { "SELECT group_concat(label, ', ') AS labels FROM child", "x, y, z" },
        { "SELECT group_concat(label) AS labels FROM child", "x,y,z" },
        { "SELECT string_agg(label, ' | ') AS labels FROM child", "x | y | z" },
        { "SELECT GROUP_CONCAT(label, ';') AS labels FROM child", "x;y;z" },
        { "SELECT group_concat(note, ',') AS labels FROM child", "n" },
    };

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_GroupConcat_Directory_JoinsTheValues(string sql, string expected)
        => AssertSingle(_dirPath, sql, expected);

    [Theory]
    [MemberData(nameof(Statements))]
    public void ExecuteQuery_GroupConcat_SingleFile_JoinsTheValues(string sql, string expected)
        => AssertSingle(_scdbPath, sql, expected);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_GroupConcatWithGroupBy_JoinsEachGroup(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery("SELECT parent_id, group_concat(label, '+') AS labels FROM child GROUP BY parent_id");
            var byParent = rows.ToDictionary(static r => Convert.ToInt64(r["parent_id"]), static r => r["labels"]?.ToString());
            Assert.Equal("x+y", byParent[1]);
            Assert.Equal("z", byParent[2]);
            Assert.True(rows.All(static r => r.ContainsKey("labels") && !r.ContainsKey("label")));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_GroupConcatOfOnlyNulls_IsNull(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            Seed(db);
            var rows = db.ExecuteQuery("SELECT parent_id, group_concat(note) AS notes FROM child GROUP BY parent_id");
            var parentOne = rows.Single(static r => Convert.ToInt64(r["parent_id"]) == 1);
            Assert.True(parentOne["notes"] is null or DBNull);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private void AssertSingle(string path, string sql, string expected)
    {
        var db = _factory.Create(path, "pw");
        try
        {
            Seed(db);
            var row = Assert.Single(db.ExecuteQuery(sql));
            Assert.Equal(["labels"], row.Keys.ToArray());
            Assert.Equal(expected, row["labels"]?.ToString());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void Seed(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE child (parent_id INTEGER, label TEXT, note TEXT)");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'x', NULL)");
        db.ExecuteSQL("INSERT INTO child VALUES (1, 'y', NULL)");
        db.ExecuteSQL("INSERT INTO child VALUES (2, 'z', 'n')");
    }
}
