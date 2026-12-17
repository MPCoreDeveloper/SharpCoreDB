// <copyright file="AstInNullTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// <c>IN</c> and <c>NOT IN</c> with a NULL on the AST path, the one a statement with a subquery or a parameter takes.
/// The evaluation was two-valued: a NULL subject was "no match", so <c>name NOT IN ('ab')</c> kept the row whose name
/// is NULL, and a NULL in the list or the subquery's column was skipped, so <c>id NOT IN (1, NULL)</c> and
/// <c>id NOT IN (SELECT tid …)</c> over a NULL tid kept rows. SQLite answers UNKNOWN in each case and leaves the row
/// out. Each expected answer is SQLite 3.53's over t (1, 'ab'), (3, NULL), (7, 'Cd') and u (10, 1), (20, NULL).
/// </summary>
public sealed class AstInNullTests : IDisposable
{
    private const string Subquery = " AND EXISTS (SELECT 1 FROM t)";

    private readonly IDatabase _db;
    private readonly string _dirPath;

    public AstInNullTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstInNull_{Guid.NewGuid():N}");
        _db = factory.Create(_dirPath, "pw");
        _db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        _db.ExecuteSQL("INSERT INTO t VALUES (1, 'ab')");
        _db.ExecuteSQL("INSERT INTO t VALUES (3, NULL)");
        _db.ExecuteSQL("INSERT INTO t VALUES (7, 'Cd')");
        _db.ExecuteSQL("CREATE TABLE u (uid INTEGER, tid INTEGER)");
        _db.ExecuteSQL("INSERT INTO u VALUES (10, 1)");
        _db.ExecuteSQL("INSERT INTO u VALUES (20, NULL)");
    }

    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Theory]
    [InlineData("name NOT IN ('ab')", new long[] { 7 })]
    [InlineData("name NOT IN ('zz')", new long[] { 1, 7 })]
    [InlineData("upper(name) NOT IN ('AB')", new long[] { 7 })]
    [InlineData("id NOT IN (1, NULL)", new long[] { })]
    [InlineData("id IN (1, NULL)", new long[] { 1 })]
    [InlineData("NOT id NOT IN (1, NULL)", new long[] { 1 })]
    [InlineData("id NOT IN (3, 7)", new long[] { 1 })]
    [InlineData("NOT name IN ('ab')", new long[] { 7 })]
    [InlineData("name NOT IN ('ab') OR id = 3", new long[] { 3, 7 })]
    [InlineData("id NOT IN (SELECT tid FROM u)", new long[] { })]
    [InlineData("id IN (SELECT tid FROM u)", new long[] { 1 })]
    [InlineData("id IN (SELECT tid FROM u) OR id = 7", new long[] { 1, 7 })]
    [InlineData("id NOT IN (SELECT tid FROM u WHERE tid IS NOT NULL)", new long[] { 3, 7 })]
    public void ExecuteQuery_InWithNullOnAstPath_FiltersAsSqlite(string condition, long[] expected)
        => AssertIds(expected, _db.ExecuteQuery($"SELECT id FROM t WHERE {condition}{Subquery} ORDER BY id"));

    [Fact]
    public void ExecuteQuery_ParameterisedNotInOverNullColumn_LeavesTheNullRowOut()
        => AssertIds([7], _db.ExecuteQuery(
            "SELECT id FROM t WHERE name NOT IN (@a) ORDER BY id",
            new Dictionary<string, object?> { ["@a"] = "ab" }));

    private static void AssertIds(long[] expected, List<Dictionary<string, object>> rows)
        => Assert.Equal(expected, rows.Select(static r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)));
}
