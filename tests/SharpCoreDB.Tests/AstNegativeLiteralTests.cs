// <copyright file="AstNegativeLiteralTests.cs" company="MPCoreDeveloper">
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
/// The AST parser (a statement with a subquery or a JOIN) reads a number as SQLite does: with a sign
/// (<c>-1</c>, <c>- 1</c>), as <c>.5</c>, with an exponent (<c>1e3</c>), and beyond the range of an <c>int</c>.
/// <c>EnhancedSqlParser.ParseLiteral</c> read only <c>\d+(\.\d+)?</c>, so <c>WHERE x = -2.5</c>, <c>abs(-3)</c> and
/// <c>IN (-1, 2)</c> were syntax errors there, an exponent was cut off at the <c>e</c>, and an integer past
/// <see cref="int.MaxValue"/> threw <see cref="OverflowException"/> from <see cref="int.Parse(string)"/>.
/// </summary>
public sealed class AstNegativeLiteralTests : IDisposable
{
    private const string Ast = " AND EXISTS (SELECT 1 FROM t)";

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public AstNegativeLiteralTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AstNegLit_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    public static TheoryData<string, string> Filters => new()
    {
        { $"SELECT id FROM t WHERE x = -2.5{Ast}", "2" },
        { $"SELECT id FROM t WHERE x < -1{Ast}", "2" },
        { $"SELECT id FROM t WHERE id > -1{Ast} ORDER BY id", "1|2|3" },
        { $"SELECT id FROM t WHERE n = -3000000000{Ast}", "3" },
        { $"SELECT id FROM t WHERE x = - 2.5{Ast}", "2" },
        { $"SELECT id FROM t WHERE x = .5{Ast}", "3" },
        { $"SELECT id FROM t WHERE n = 1e3{Ast}", "1" },
        { $"SELECT id FROM t WHERE id IN (-1, 2){Ast}", "2" },
        { "SELECT a.id FROM t a JOIN t b ON a.id = b.id WHERE a.x = -2.5", "2" },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public void ExecuteQuery_AstPathNumberLiteral_FiltersAsSqlite(string sql, string expectedIds)
    {
        var rows = Query(sql);

        Assert.Equal(expectedIds, string.Join("|", rows.Select(static r => Convert.ToString(r.Values.First(), CultureInfo.InvariantCulture))));
    }

    [Fact]
    public void ExecuteQuery_AstPathNegativeArgument_IsEvaluated()
    {
        var row = Assert.Single(Query($"SELECT abs(-3) AS v FROM t WHERE id = 1{Ast}"));

        Assert.Equal(3L, Convert.ToInt64(row["v"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ExecuteQuery_AstPathNegativeSelectItem_IsTheValue()
    {
        var row = Assert.Single(Query($"SELECT -1 AS v FROM t WHERE id = 1{Ast}"));

        Assert.Equal(-1L, Convert.ToInt64(row["v"], CultureInfo.InvariantCulture));
    }

    private System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>> Query(string sql)
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, x REAL, n BIGINT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 1.5, 1000)");
            db.ExecuteSQL("INSERT INTO t VALUES (2, -2.5, 7)");
            db.ExecuteSQL("INSERT INTO t VALUES (3, 0.5, -3000000000)");
            return db.ExecuteQuery(sql);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
