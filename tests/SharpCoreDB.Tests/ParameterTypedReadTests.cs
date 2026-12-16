// <copyright file="ParameterTypedReadTests.cs" company="MPCoreDeveloper">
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
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Issue #674, step 1 (completed): a parameterised <c>SELECT</c> is parsed from its TEMPLATE into an AST that carries a
/// <see cref="ParameterNode"/>, and the executor resolves the value from the dictionary — the value never becomes
/// statement text. Before this the enhanced parser had no production for <c>@name</c> (only <c>?</c>), so the typed
/// route could never run and every parameterised read fell back to rendering the value into the statement.
/// </summary>
public sealed class ParameterTypedReadTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ParamTypedReads_{Guid.NewGuid():N}");

    public ParameterTypedReadTests()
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

        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, kind TEXT, label TEXT)");
        db.ExecuteSQL("INSERT INTO items VALUES (1, 'r', 'one')");
        db.ExecuteSQL("INSERT INTO items VALUES (2, 'v', 'two')");
        db.ExecuteSQL("INSERT INTO items VALUES (3, 'v', 'three')");
        db.ExecuteSQL("INSERT INTO items VALUES (4, NULL, 'four')");
        return db;
    }

    private static List<int> Ids(IDatabase db, string sql, Dictionary<string, object?> parameters) =>
        [.. db.ExecuteQuery(sql, parameters).Select(static r => Convert.ToInt32(r["id"]))];

    [Fact]
    public void Parser_ReadsANamedParameter_IntoAParameterNode()
    {
        var parser = new EnhancedSqlParser();
        var node = parser.Parse("SELECT id FROM items WHERE label = @label AND kind = :kind");

        Assert.False(parser.HasErrors, string.Join(" ", parser.Errors));
        var select = Assert.IsType<SelectNode>(node);
        var where = select.Where?.Condition as BinaryExpressionNode;
        Assert.NotNull(where);
        Assert.Equal("AND", where!.Operator);

        // Both placeholder styles become a ParameterNode that carries the name without its marker.
        var names = CollectParameterNames(select.Where!.Condition!);
        Assert.Contains("label", names);
        Assert.Contains("kind", names);
    }

    private static List<string> CollectParameterNames(ExpressionNode expression) => expression switch
    {
        ParameterNode parameter => [parameter.ParameterName],
        BinaryExpressionNode binary =>
            [.. CollectParameterNames(binary.Left), .. binary.Right is null ? [] : CollectParameterNames(binary.Right)],
        _ => [],
    };
    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void ParenthesizedOr_WithParameters_ReturnsBothRows(string layout)
    {
        var db = Create(layout, "or");

        var ids = Ids(
            db,
            "SELECT id FROM items WHERE (kind = @a OR label = @b) AND id <> 4 ORDER BY id",
            new Dictionary<string, object?> { ["@a"] = "r", ["@b"] = "three" });

        Assert.Equal([1, 3], ids);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void OrChain_WithTheSameParameter_ReturnsEveryMatchingRow(string layout)
    {
        var db = Create(layout, "orchain");

        var ids = Ids(
            db,
            "SELECT id FROM items WHERE kind = @k OR kind = @k ORDER BY id",
            new Dictionary<string, object?> { ["@k"] = "v" });

        Assert.Equal([2, 3], ids);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void InList_WithParameters_ReturnsTheListedRows(string layout)
    {
        var db = Create(layout, "inlist");

        var ids = Ids(
            db,
            "SELECT id FROM items WHERE id IN (@a, @b) ORDER BY id",
            new Dictionary<string, object?> { ["@a"] = 1, ["@b"] = 3 });

        Assert.Equal([1, 3], ids);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Not_WithAParameter_LeavesTheUnknownRowOut(string layout)
    {
        var db = Create(layout, "notnull");

        // Row 4 has kind NULL: NOT (NULL = 'r') is UNKNOWN, so it is not returned (SQL's three-valued logic).
        var ids = Ids(
            db,
            "SELECT id FROM items WHERE NOT kind = @k ORDER BY id",
            new Dictionary<string, object?> { ["@k"] = "r" });

        Assert.Equal([2, 3], ids);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void MissingParameter_IsReported_NotTreatedAsNull(string layout)
    {
        var db = Create(layout, "missing");

        var ex = Assert.Throws<ArgumentException>(() => db.ExecuteQuery(
            "SELECT id FROM items WHERE label = @label",
            new Dictionary<string, object?> { ["@other"] = "x" }));

        Assert.Contains("Missing required parameter", ex.Message, StringComparison.Ordinal);
    }
}
