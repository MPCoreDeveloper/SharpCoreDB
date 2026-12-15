// <copyright file="CompiledQueryParameterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <c>ExecuteCompiledQuery</c> with parameters and with shapes the compiled executor cannot run, in both storage
/// layouts. Measured 2026-12-15 on the code before this: in directory mode
/// <c>Prepare("SELECT id FROM t WHERE id = @id")</c> + <c>ExecuteCompiledQuery(stmt, { id = 1 })</c> answered zero rows
/// (CompiledQueryExecutor.Execute ignored its <c>parameters</c> argument and filtered with the delegate the plan compiled,
/// which compared the column to the parameter's NAME), and <c>Prepare("SELECT COUNT(*) AS c FROM t")</c> answered one
/// empty row per table row because the compiler built a plan for a select list it cannot aggregate. Single-file already
/// answered both correctly — the two layouts share the parser, so the directory path now falls back to it the same way.
/// </summary>
public sealed class CompiledQueryParameterTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CompiledParams_{Guid.NewGuid():N}");

    public CompiledQueryParameterTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not a test result.
        }
    }

    private IDatabase Create(string layout, string name)
    {
        var path = Path.Combine(_root, $"{name}.{layout}");
        var db = layout == "scdb"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'alpha')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'beta')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'gamma')");
        return db;
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ExecuteCompiledQuery_WithNamedParameter_ReturnsTheMatchingRow(string layout)
    {
        var db = Create(layout, "param");
        var stmt = db.Prepare("SELECT id, name FROM t WHERE id = @id");

        var rows = db.ExecuteCompiledQuery(stmt, new Dictionary<string, object?> { ["id"] = 2 });

        var row = Assert.Single(rows);
        Assert.Equal(2, Convert.ToInt32(row["id"]));
        Assert.Equal("beta", row["name"]);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ExecuteCompiledQuery_SameStatementWithAnotherValue_ReturnsThatRow(string layout)
    {
        var db = Create(layout, "other");
        var stmt = db.Prepare("SELECT id FROM t WHERE name = @name");

        var first = db.ExecuteCompiledQuery(stmt, new Dictionary<string, object?> { ["name"] = "alpha" });
        var second = db.ExecuteCompiledQuery(stmt, new Dictionary<string, object?> { ["name"] = "gamma" });

        Assert.Equal(1, Convert.ToInt32(Assert.Single(first)["id"]));
        Assert.Equal(3, Convert.ToInt32(Assert.Single(second)["id"]));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ExecuteCompiledQuery_WithAggregate_ReturnsOneCountedRow(string layout)
    {
        var db = Create(layout, "count");
        var stmt = db.Prepare("SELECT COUNT(*) AS c FROM t");

        var row = Assert.Single(db.ExecuteCompiledQuery(stmt));

        Assert.Equal(3, Convert.ToInt32(row["c"]));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ExecuteCompiledQuery_WithLiteral_StillUsesTheCompiledPath(string layout)
    {
        var db = Create(layout, "literal");
        var stmt = db.Prepare("SELECT id, name FROM t WHERE id = 3 ORDER BY id");

        var row = Assert.Single(db.ExecuteCompiledQuery(stmt));

        Assert.Equal(3, Convert.ToInt32(row["id"]));
        Assert.Equal("gamma", row["name"]);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ExecuteCompiledQuery_WithOrderByAndLimit_ReturnsThePagedRows(string layout)
    {
        var db = Create(layout, "paged");
        var stmt = db.Prepare("SELECT id FROM t ORDER BY id DESC LIMIT 2");

        var ids = db.ExecuteCompiledQuery(stmt).Select(static r => Convert.ToInt32(r["id"])).ToList();

        Assert.Equal([3, 2], ids);
    }
}
