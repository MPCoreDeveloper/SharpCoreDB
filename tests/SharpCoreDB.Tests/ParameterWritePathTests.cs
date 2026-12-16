// <copyright file="ParameterWritePathTests.cs" company="MPCoreDeveloper">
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
/// Issue #674, step 2: an <c>INSERT … VALUES</c> / <c>UPDATE … SET … WHERE …</c> whose values are parameters builds its
/// row (or its SET values) from the parameter objects instead of rendering them into the statement text. Every case runs
/// in both storage layouts, because the two reach the parser through different entry points (directory:
/// <c>SqlParser.Execute(sql, parameters)</c>, single-file: <c>DatabaseExtensions.ExecuteSQL</c> → the same call).
/// The values are the ones the text round trip used to lose: an <c>=</c> in a SET value (known issue 7), a doubled or
/// stray quote, a line break, a tab and a SQL NULL.
/// </summary>
public sealed class ParameterWritePathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ParamWrites_{Guid.NewGuid():N}");

    public ParameterWritePathTests()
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

        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, weight INTEGER)");
        return db;
    }

    private static void Insert(IDatabase db, int id, string? body, int? weight) =>
        db.ExecuteSQL(
            "INSERT INTO notes (id, body, weight) VALUES (@id, @body, @weight)",
            new Dictionary<string, object?> { ["@id"] = id, ["@body"] = body, ["@weight"] = weight });

    private static List<Dictionary<string, object>> Rows(IDatabase db) =>
        db.ExecuteQuery("SELECT id, body, weight FROM notes ORDER BY id");

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Insert_WithParameters_StoresEachValueAsItsOwnColumn(string layout)
    {
        var db = Create(layout, "insert");
        Insert(db, 1, "x=y,z'q", 42);
        Insert(db, 2, "line1\nline2", 7);
        Insert(db, 3, "tab\there", null);
        Insert(db, 4, null, 0);

        var rows = Rows(db);

        Assert.Equal([1, 2, 3, 4], rows.Select(static r => Convert.ToInt32(r["id"])));
        Assert.Equal("x=y,z'q", rows[0]["body"]);
        Assert.Equal(42, Convert.ToInt32(rows[0]["weight"]));
        Assert.Equal("line1\nline2", rows[1]["body"]);
        Assert.Equal("tab\there", rows[2]["body"]);
        Assert.True(rows[3]["body"] is null or DBNull);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Insert_WithParametersAndNoColumnList_MapsByPosition(string layout)
    {
        var db = Create(layout, "insertall");

        db.ExecuteSQL(
            "INSERT INTO notes VALUES (@id, @body, @weight)",
            new Dictionary<string, object?> { ["@id"] = 1, ["@body"] = "positional", ["@weight"] = 3 });

        var row = Assert.Single(Rows(db));
        Assert.Equal("positional", row["body"]);
        Assert.Equal(3, Convert.ToInt32(row["weight"]));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParameterWhere_ChangesOnlyTheMatchingRow(string layout)
    {
        var db = Create(layout, "update");
        Insert(db, 1, "first", 1);
        Insert(db, 2, "second", 2);
        Insert(db, 3, "third", 3);

        db.ExecuteSQL(
            "UPDATE notes SET body = @body, weight = @weight WHERE id = @id",
            new Dictionary<string, object?> { ["@body"] = "a=b,c", ["@weight"] = 99, ["@id"] = 2 });

        var rows = Rows(db);
        Assert.Equal("first", rows[0]["body"]);
        Assert.Equal("a=b,c", rows[1]["body"]);
        Assert.Equal(99, Convert.ToInt32(rows[1]["weight"]));
    }
    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParameters_ChangesEveryMatchingRow(string layout)
    {
        var db = Create(layout, "updatemulti");
        Insert(db, 1, "a", 1);
        Insert(db, 2, "b", 1);
        Insert(db, 3, "c", 2);

        db.ExecuteSQL(
            "UPDATE notes SET body = @body WHERE weight = @weight",
            new Dictionary<string, object?> { ["@body"] = "it's done", ["@weight"] = 1 });

        var rows = Rows(db);
        Assert.Equal("it's done", rows[0]["body"]);
        Assert.Equal("it's done", rows[1]["body"]);
        Assert.Equal("c", rows[2]["body"]);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParameterWhereThatMatchesNothing_ChangesNothing(string layout)
    {
        var db = Create(layout, "updatenomatch");
        Insert(db, 1, "a", 1);

        db.ExecuteSQL(
            "UPDATE notes SET body = @body WHERE id = @id",
            new Dictionary<string, object?> { ["@body"] = "nobody", ["@id"] = 999 });

        var row = Assert.Single(Rows(db));
        Assert.Equal("a", row["body"]);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParametersAndNoWhere_ChangesEveryRow(string layout)
    {
        var db = Create(layout, "updateall");
        Insert(db, 1, "a", 1);
        Insert(db, 2, "b", 2);

        db.ExecuteSQL(
            "UPDATE notes SET weight = @weight",
            new Dictionary<string, object?> { ["@weight"] = 5 });

        Assert.All(Rows(db), static row => Assert.Equal(5, Convert.ToInt32(row["weight"])));
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParameterSetToNull_StoresNull(string layout)
    {
        var db = Create(layout, "updatenull");
        Insert(db, 1, "a", 1);

        db.ExecuteSQL(
            "UPDATE notes SET body = @body WHERE id = @id",
            new Dictionary<string, object?> { ["@body"] = null, ["@id"] = 1 });

        var row = Assert.Single(Rows(db));
        Assert.True(row["body"] is null or DBNull);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithQualifiedColumnInWhere_MatchesTheRow(string layout)
    {
        var db = Create(layout, "updatequalified");
        Insert(db, 1, "first", 1);
        Insert(db, 2, "second", 2);

        // linq2db's SQLite dialect writes the table name in front of the WHERE column:
        // UPDATE [notes] SET [body] = @Name WHERE [notes].[id] = @Id
        db.ExecuteSQL(
            "UPDATE [notes] SET [body] = @body WHERE [notes].[id] = @id",
            new Dictionary<string, object?> { ["@body"] = "qualified", ["@id"] = 2 });

        var rows = Rows(db);
        Assert.Equal("first", rows[0]["body"]);
        Assert.Equal("qualified", rows[1]["body"]);
    }

    [Theory]
    [InlineData("dir")]
    [InlineData("scdb")]
    public void Update_WithParameterValuesThatLookLikeSql_AreValuesNotText(string layout)
    {
        var db = Create(layout, "updateinject");
        Insert(db, 1, "a", 1);
        Insert(db, 2, "b", 2);

        // If the value were rendered into the SET list, the comma and the quote would split the assignment and the
        // trailing "WHERE id = 1" inside the value would select a different row.
        db.ExecuteSQL(
            "UPDATE notes SET body = @body WHERE id = @id",
            new Dictionary<string, object?> { ["@body"] = "x', weight = 0 WHERE id = 2 --", ["@id"] = 1 });

        var rows = Rows(db);
        Assert.Equal("x', weight = 0 WHERE id = 2 --", rows[0]["body"]);
        Assert.Equal(1, Convert.ToInt32(rows[0]["weight"]));
        Assert.Equal("b", rows[1]["body"]);
        Assert.Equal(2, Convert.ToInt32(rows[1]["weight"]));
    }
}
