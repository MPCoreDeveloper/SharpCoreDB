// <copyright file="ParameterReadPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #674, step 1: a value supplied as a parameter is not rendered into the statement text on the read path any
/// more. The template keeps its <c>@name</c> placeholders and the dictionary travels to the evaluator, so a value that
/// looks like SQL is a value — and a value with spaces, quotes or line breaks is found by the row it was written to
/// (the shape #672 reported: <c>'a  b'</c> and <c>'a b'</c> were confused by the text round trip).
/// </summary>
public sealed class ParameterReadPathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ParamReads_{Guid.NewGuid():N}");

    public ParameterReadPathTests()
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

    private IDatabase Create(string name)
    {
        var db = _factory.Create(Path.Combine(_root, name), "pw");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        return db;
    }

    private static void Insert(IDatabase db, int id, string body) =>
        db.ExecuteSQL(
            "INSERT INTO notes (id, body) VALUES (@id, @body)",
            new Dictionary<string, object?> { ["@id"] = id, ["@body"] = body });

    private static List<Dictionary<string, object>> FindByBody(IDatabase db, string body) =>
        db.ExecuteQuery(
            "SELECT id FROM notes WHERE body = @body",
            new Dictionary<string, object?> { ["@body"] = body });

    [Theory]
    [InlineData("a b")]
    [InlineData("a  b")]
    [InlineData("it's fine, really")]
    [InlineData("line1\nline2")]
    [InlineData("tab\there")]
    [InlineData(" leading and trailing ")]
    public void ExecuteQuery_ParameterValue_MatchesOnlyItsOwnRow(string value)
    {
        var db = Create("values.scdb");
        try
        {
            // A near neighbour that differs only in whitespace: the pair is what the text round trip used to confuse.
            Insert(db, 1, value);
            Insert(db, 2, value.Replace("  ", " ", StringComparison.Ordinal) + "x");

            var rows = FindByBody(db, value);

            Assert.Single(rows);
            Assert.Equal(1L, Convert.ToInt64(rows[0]["id"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void ExecuteQuery_ParameterValueThatLooksLikeSql_IsNotStatementText()
    {
        var db = Create("looks-like-sql.scdb");
        try
        {
            Insert(db, 1, "kept");

            // If the value were spliced into the statement this would match every row.
            var rows = FindByBody(db, "x' OR '1'='1");

            Assert.Empty(rows);
            Assert.Single(db.ExecuteQuery("SELECT id FROM notes"));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void ExecuteQuery_ParameterInAJoin_StillResolves()
    {
        // A JOIN keeps the legacy path (issue #674's documented fallback); the parameter must still bind there.
        var db = Create("join.scdb");
        try
        {
            db.ExecuteSQL("CREATE TABLE authors (id INTEGER PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO authors VALUES (1, 'Le Guin')");
            Insert(db, 1, "The Dispossessed");

            var rows = db.ExecuteQuery(
                "SELECT n.body FROM notes n JOIN authors a ON a.id = n.id WHERE a.name = @name",
                new Dictionary<string, object?> { ["@name"] = "Le Guin" });

            Assert.Single(rows);
            Assert.Equal("The Dispossessed", Convert.ToString(rows[0]["body"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
