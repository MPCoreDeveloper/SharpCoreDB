// <copyright file="NullPredicateTests.cs" company="MPCoreDeveloper">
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
/// Issue #580, gap 2. Measured on 2026-12-06: a predicate that meets a <c>NULL</c> disagreed between the storage modes
/// and both departed from SQL's three-valued logic. Rows: <c>(1,'Ann',30)</c>, <c>(2,'Bob',40)</c>, <c>(3,'Cid',NULL)</c>.
/// <para>
/// Directory mode let the <c>NULL</c> satisfy <c>&lt;&gt;</c>, <c>!=</c>, <c>&lt;</c> and <c>NOT (=)</c>; single-file mode
/// excluded it from the comparisons but answered **zero rows** for <c>NOT (…)</c>; <c>NOT IN</c> included it in both.
/// SQL: a comparison with NULL is UNKNOWN, so the row is not returned — one row for every predicate below.
/// </para>
/// </summary>
public sealed class NullPredicateTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_NullPred580_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public NullPredicateTests()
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

    [Theory(Skip = "#580 gap 2 - red harness, kept for the fix: the measured matrix is in the doc comment")]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Comparison_WithNullInTheColumn_ExcludesTheNullRow(string mode)
    {
        var db = Open(mode);

        Assert.Equal(["Bob"], Ids(db, "SELECT name FROM users WHERE age <> 30 ORDER BY name"));
        Assert.Equal(["Bob"], Ids(db, "SELECT name FROM users WHERE age != 30 ORDER BY name"));
        Assert.Equal(["Ann"], Ids(db, "SELECT name FROM users WHERE age < 40 ORDER BY name"));
    }

    [Theory(Skip = "#580 gap 2 - red harness, kept for the fix: the measured matrix is in the doc comment")]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void NegatedPredicate_WithANullRow_ReturnsTheNonMatchingRowsOnly(string mode)
    {
        var db = Open(mode);

        Assert.Equal(["Bob"], Ids(db, "SELECT name FROM users WHERE NOT (age = 30) ORDER BY name"));
        Assert.Equal(["Bob"], Ids(db, "SELECT name FROM users WHERE age NOT IN (30) ORDER BY name"));
    }

    [Theory(Skip = "#580 gap 2 - red harness, kept for the fix: the measured matrix is in the doc comment")]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void NullPredicates_ThatDoNotMeetTheNull_AreUnchanged(string mode)
    {
        var db = Open(mode);

        // Controls: these already agree between the modes and with SQL, so the fix must not disturb them.
        Assert.Equal(["Ann"], Ids(db, "SELECT name FROM users WHERE age = 30 ORDER BY name"));
        Assert.Equal(["Cid"], Ids(db, "SELECT name FROM users WHERE age IS NULL ORDER BY name"));
        Assert.Equal(["Ann", "Bob"], Ids(db, "SELECT name FROM users WHERE age IS NOT NULL ORDER BY name"));
        Assert.Equal(["Bob"], Ids(db, "SELECT name FROM users WHERE age <> 30 AND age IS NOT NULL ORDER BY name"));
    }

    private static string[] Ids(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(row => Convert.ToString(row["id"]) is { } id && id == "1" ? "Ann" : Convert.ToString(row["id"]) is { } other && other == "2" ? "Bob" : "Cid")];

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(Path.Combine(this._root, "pred.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(Path.Combine(this._root, "pred_dir"), "pw");

        this._opened.Add(db);
        db.ExecuteSQL("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        db.ExecuteSQL("INSERT INTO users VALUES (1, 'Ann', 30)");
        db.ExecuteSQL("INSERT INTO users VALUES (2, 'Bob', 40)");
        db.ExecuteSQL("INSERT INTO users VALUES (3, 'Cid', NULL)");
        return db;
    }
}
