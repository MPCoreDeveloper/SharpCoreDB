// <copyright file="SelectPagingAndOrderingSyntaxTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #546, items 3 and 4, plus the case-sensitivity defect found while reproducing them.
/// <para>
/// Item 3: <c>LIMIT n OFFSET m</c> threw <c>ArgumentException: Invalid LIMIT clause</c> (fixed in 2.2.0) and a bare
/// <c>OFFSET m</c> was silently ignored — a client could believe it had page 2 while it received page 1. SQLite
/// rejects that statement, so it is rejected here with a message naming the supported form.
/// </para>
/// <para>
/// Item 4: <c>ORDER BY "column" DESC</c> was treated as ascending while the unquoted key sorted descending (fixed in
/// 2.2.0). The cases below pin quoted, bracketed, backticked and reserved-word identifiers, and mixed directions.
/// </para>
/// <para>
/// Found while reproducing: the legacy SELECT path looked its keywords up with <c>Array.IndexOf</c>, which is
/// ordinal, so <c>select id from t limit 1</c> missed every clause and was answered as a literal SELECT (one row).
/// </para>
/// </summary>
public sealed class SelectPagingAndOrderingSyntaxTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Paging546_{Guid.NewGuid():N}");

    public SelectPagingAndOrderingSyntaxTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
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
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [InlineData("directory", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT 2 OFFSET 1", new[] { 2, 3 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT 2 OFFSET 1", new[] { 2, 3 })]
    [InlineData("directory", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT 1, 2", new[] { 2, 3 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT 1, 2", new[] { 2, 3 })]
    [InlineData("directory", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT -1 OFFSET 2", new[] { 3 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY \"id\" ASC LIMIT -1 OFFSET 2", new[] { 3 })]
    public void Limit_WithOffset_ReturnsTheRequestedWindow(string mode, string sql, int[] expected)
    {
        var db = Open(mode);

        Assert.Equal(expected, Ids(db, sql));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Offset_WithoutLimit_IsRejectedInsteadOfIgnored(string mode)
    {
        var db = Open(mode);

        var error = Assert.Throws<ArgumentException>(
            () => db.ExecuteQuery("SELECT id FROM t ORDER BY \"id\" ASC OFFSET 1"));

        Assert.Contains("OFFSET requires a LIMIT", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory", "SELECT id FROM t ORDER BY \"id\" DESC", new[] { 3, 2, 1 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY \"id\" DESC", new[] { 3, 2, 1 })]
    [InlineData("directory", "SELECT id FROM t ORDER BY [id] DESC", new[] { 3, 2, 1 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY [id] DESC", new[] { 3, 2, 1 })]
    [InlineData("directory", "SELECT id FROM t ORDER BY `id` DESC", new[] { 3, 2, 1 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY `id` DESC", new[] { 3, 2, 1 })]
    [InlineData("directory", "SELECT id FROM t ORDER BY \"id\" DESC LIMIT 2", new[] { 3, 2 })]
    [InlineData("single-file", "SELECT id FROM t ORDER BY \"id\" DESC LIMIT 2", new[] { 3, 2 })]
    public void OrderBy_QuotedIdentifier_HonoursAscAndDesc(string mode, string sql, int[] expected)
    {
        var db = Open(mode);

        Assert.Equal(expected, Ids(db, sql));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void OrderBy_MixedDirectionsOnQuotedKeys_SortsEachKeyIndependently(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("INSERT INTO t (id, grp) VALUES (4, 1)");
        db.ExecuteSQL("INSERT INTO t (id, grp) VALUES (5, 1)");

        // id 4, 5 and 1 share grp 1, so the second-key DESC must reverse only them: 5, 4, 1, then grp 2: 3, 2.
        Assert.Equal(
            new[] { 5, 4, 1, 3, 2 },
            Ids(db, "SELECT id FROM t ORDER BY \"grp\" ASC, \"id\" DESC"));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void OrderBy_QuotedReservedWord_SortsDescending(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE reserved (id INTEGER PRIMARY KEY, \"order\" INTEGER)");
        db.ExecuteSQL("INSERT INTO reserved (id, \"order\") VALUES (1, 10)");
        db.ExecuteSQL("INSERT INTO reserved (id, \"order\") VALUES (2, 30)");
        db.ExecuteSQL("INSERT INTO reserved (id, \"order\") VALUES (3, 20)");

        var ids = db.ExecuteQuery("SELECT id FROM reserved ORDER BY \"order\" DESC")
            .Select(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture))
            .ToArray();

        Assert.Equal(new[] { 2, 3, 1 }, ids);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Select_LowerCaseKeywords_AreHonoured(string mode)
    {
        var db = Open(mode);

        // Before the fix this returned one row containing the SELECT text: every clause was missed because the
        // keyword lookup compared ordinally.
        Assert.Equal(
            new[] { 2, 3 },
            Ids(db, "select id from t where id > 1 order by id limit 2"));
        Assert.Equal(
            new[] { 2, 1 },
            Ids(db, "select id from t order by id desc limit 2 offset 1"));
    }

    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(Path.Combine(_root, $"db_{Guid.NewGuid():N}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(_root, $"db_{Guid.NewGuid():N}"), "pw");

        _opened.Add(db);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, grp INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, grp) VALUES (1, 1)");
        db.ExecuteSQL("INSERT INTO t (id, grp) VALUES (2, 2)");
        db.ExecuteSQL("INSERT INTO t (id, grp) VALUES (3, 2)");
        return db;
    }

    private static int[] Ids(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(r => Convert.ToInt32(r["id"], CultureInfo.InvariantCulture))];
}
