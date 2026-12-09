// <copyright file="SqlAggregateProjectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Services;
using System;
using System.IO;
using Xunit;

/// <summary>
/// Aggregate projections: the fast <c>COUNT(*)</c> path may only answer a statement whose select list *is*
/// <c>COUNT(*)</c>, and SQLite names that projection — by its alias when the statement gives one.
/// </summary>
/// <remarks>
/// The shortcut used to trigger on "the select clause contains <c>COUNT(*)</c>" and always named the column
/// <c>cnt</c>. A statement such as <c>SELECT author_id, COUNT(*) AS n, AVG(price) … GROUP BY author_id</c> therefore
/// came back as a single <c>cnt</c> column with one row — every other column and the grouping silently dropped — and
/// <c>SELECT COUNT(*) AS c</c> answered a column named <c>cnt</c>, which a name-based reader cannot find.
/// An unaliased <c>COUNT(*)</c> keeps <c>cnt</c>: the EF Core provider and the information_schema views read it.
/// </remarks>
public sealed class SqlAggregateProjectionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public SqlAggregateProjectionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AggProjection_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dirPath))
            {
                Directory.Delete(_dirPath, true);
            }
        }
        catch
        {
            // A leaked temp directory must not fail the test.
        }
    }

    [Fact]
    public void CountStar_WithAlias_ReportsTheAliasAsTheColumnName()
    {
        var db = Seed();
        try
        {
            var rows = db.ExecuteQuery("SELECT COUNT(*) AS c FROM agg_probe");

            var row = Assert.Single(rows);
            Assert.Equal(3L, Convert.ToInt64(row["c"]));
            Assert.DoesNotContain("cnt", row.Keys, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void CountStar_WithoutAlias_KeepsTheCntColumn()
    {
        var db = Seed();
        try
        {
            // EF Core projection and the information_schema views read this name.
            var rows = db.ExecuteQuery("SELECT COUNT(*) FROM agg_probe");

            Assert.Equal(3L, Convert.ToInt64(Assert.Single(rows)["cnt"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void CountStar_WithAWhereClause_CountsTheFilteredRows()
    {
        var db = Seed();
        try
        {
            var rows = db.ExecuteQuery("SELECT COUNT(*) AS matching FROM agg_probe WHERE grp = 'a'");

            Assert.Equal(2L, Convert.ToInt64(Assert.Single(rows)["matching"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void CountStar_InsideALargerSelectList_KeepsTheOtherColumnsAndTheGrouping()
    {
        var db = Seed();
        try
        {
            var rows = db.ExecuteQuery(
                "SELECT grp, COUNT(*) AS n FROM agg_probe GROUP BY grp");

            // Two groups, each with its own count — not one row holding the table's total.
            Assert.Equal(2, rows.Count);
            Assert.All(rows, static row => Assert.True(row.ContainsKey("grp")));
            Assert.All(rows, static row => Assert.True(row.ContainsKey("n")));
            Assert.Equal(2L, Convert.ToInt64(rows.Single(static r => (string)r["grp"] == "a")["n"]));
            Assert.Equal(1L, Convert.ToInt64(rows.Single(static r => (string)r["grp"] == "b")["n"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private SharpCoreDB.Interfaces.IDatabase Seed()
    {
        var db = _factory.Create(_dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE agg_probe (id INT PRIMARY KEY, grp TEXT, price DOUBLE)");
        db.ExecuteSQL("INSERT INTO agg_probe (id, grp, price) VALUES (1, 'a', 10)");
        db.ExecuteSQL("INSERT INTO agg_probe (id, grp, price) VALUES (2, 'a', 20)");
        db.ExecuteSQL("INSERT INTO agg_probe (id, grp, price) VALUES (3, 'b', 30)");
        return db;
    }
}
