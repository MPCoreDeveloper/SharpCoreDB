// <copyright file="NullAggregateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #580, gap 3: <c>SUM</c>/<c>AVG</c>/<c>MIN</c>/<c>MAX</c> over a column that contains a <c>NULL</c> answered
/// <c>InvalidCastException: Object cannot be cast from DBNull to other types</c> on both storage layouts, while SQL (and
/// SQLite) ignore the NULL. <c>COUNT(*)</c> and <c>COUNT(col)</c> were already correct, so they are asserted here too
/// to pin the difference.
/// </summary>
public sealed class NullAggregateTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_NullAgg580_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public NullAggregateTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Aggregate_OverAColumnContainingNull_IgnoresTheNull(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE payments (id INTEGER PRIMARY KEY, amount INTEGER)");
        db.ExecuteSQL("INSERT INTO payments VALUES (1, 100)");
        db.ExecuteSQL("INSERT INTO payments VALUES (2, NULL)");
        db.ExecuteSQL("INSERT INTO payments VALUES (3, 50)");

        Assert.Equal(150L, Convert.ToInt64(Scalar(db, "SELECT SUM(amount) AS v FROM payments")));
        Assert.Equal(75d, Convert.ToDouble(Scalar(db, "SELECT AVG(amount) AS v FROM payments")));
        Assert.Equal(50L, Convert.ToInt64(Scalar(db, "SELECT MIN(amount) AS v FROM payments")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(db, "SELECT MAX(amount) AS v FROM payments")));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Aggregate_CountDistinguishesStarFromAColumn(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE payments (id INTEGER PRIMARY KEY, amount INTEGER)");
        db.ExecuteSQL("INSERT INTO payments VALUES (1, 100)");
        db.ExecuteSQL("INSERT INTO payments VALUES (2, NULL)");

        // One aggregate per query, read positionally: the aggregate path names its column by function, not by alias.
        Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT COUNT(*) AS all_rows FROM payments")));
        Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT COUNT(amount) AS non_null FROM payments")));
    }

    private static object? Scalar(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Single().Values.Single();

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(Path.Combine(this._root, "pay.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(Path.Combine(this._root, "pay_dir"), "pw");

        this._opened.Add(db);
        return db;
    }
}
