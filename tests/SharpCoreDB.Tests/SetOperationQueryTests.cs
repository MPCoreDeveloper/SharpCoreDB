// <copyright file="SetOperationQueryTests.cs" company="MPCoreDeveloper">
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
/// UNION / INTERSECT / EXCEPT through <c>ExecuteQuery</c>, in both storage layouts. Until 2026-12-15 the routing in
/// <c>SqlParser.ExecuteSelectQuery</c> never sent a set operation to <c>AstExecutor.ExecuteSetOperation</c>: the legacy
/// single-table path read <c>WHERE id = 1 UNION SELECT id FROM t WHERE id = 2</c> as part of the first arm's WHERE
/// clause, so a union of two filtered arms answered one row in directory mode and none in single-file mode, INTERSECT
/// answered both rows and EXCEPT answered the one row that should have been removed. A union of two identical arms
/// looked right by accident (the same table scanned twice). Every assertion here was red on that code.
/// </summary>
public sealed class SetOperationQueryTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_SetOps_{Guid.NewGuid():N}");

    public SetOperationQueryTests()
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

        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, grp TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'a')");
        return db;
    }

    private static List<int> Ids(IDatabase db, string sql, Dictionary<string, object?>? parameters = null) =>
        [.. db.ExecuteQuery(sql, parameters).Select(static r => Convert.ToInt32(r["id"]))];

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Union_OfTwoFilteredArms_ReturnsBothRows(string layout)
    {
        var db = Create(layout, "union");

        Assert.Equal([1, 2], Ids(db, "SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2 ORDER BY id"));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void UnionAll_OfTwoFilteredArms_KeepsDuplicates(string layout)
    {
        var db = Create(layout, "unionall");

        // Rows with grp = 'a' are 1 and 3, and the second arm adds 1 again: UNION ALL keeps all three.
        Assert.Equal([1, 1, 3], Ids(db, "SELECT id FROM t WHERE grp = 'a' UNION ALL SELECT id FROM t WHERE id = 1 ORDER BY id"));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Union_OfTwoProjections_Deduplicates(string layout)
    {
        var db = Create(layout, "dedupe");

        var groups = db.ExecuteQuery("SELECT grp FROM t UNION SELECT grp FROM t ORDER BY grp")
            .Select(static r => r["grp"].ToString())
            .ToList();

        Assert.Equal(["a", "b"], groups);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Intersect_OfTwoFilteredArms_ReturnsTheSharedRow(string layout)
    {
        var db = Create(layout, "intersect");

        Assert.Equal([2], Ids(db, "SELECT id FROM t WHERE id <= 2 INTERSECT SELECT id FROM t WHERE id >= 2 ORDER BY id"));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Except_OfTwoFilteredArms_RemovesTheRightRow(string layout)
    {
        var db = Create(layout, "except");

        Assert.Equal([1, 3], Ids(db, "SELECT id FROM t EXCEPT SELECT id FROM t WHERE id = 2 ORDER BY id"));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Union_WithParameterInOneArm_ResolvesTheParameter(string layout)
    {
        var db = Create(layout, "param");

        var ids = Ids(
            db,
            "SELECT id FROM t WHERE grp = @g UNION SELECT id FROM t WHERE id = 3 ORDER BY id",
            new Dictionary<string, object?> { ["g"] = "b" });

        Assert.Equal([2, 3], ids);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void SetOperationWord_InAStringLiteral_IsNotASetOperation(string layout)
    {
        var db = Create(layout, "literal");

        // The detector must not look inside string literals: this is a plain SELECT whose value happens to hold the word.
        Assert.Empty(Ids(db, "SELECT id FROM t WHERE grp = 'a union b'"));
    }
}
