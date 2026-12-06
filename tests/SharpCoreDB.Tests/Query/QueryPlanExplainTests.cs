// <copyright file="QueryPlanExplainTests.cs" company="MPCoreDeveloper">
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
/// Issue #569: <c>EXPLAIN</c> used to print a free-text line and return no rows. It now returns one row carrying the
/// versioned, JSON-serializable plan model (<c>version</c>, <c>format</c>, <c>plan</c>) — the same model the gRPC
/// <c>Explain</c> RPC returns — in both storage modes, deterministic for the same statement.
/// </summary>
public sealed class QueryPlanExplainTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Explain569_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public QueryPlanExplainTests()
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
    public void Explain_ReturnsAVersionedJsonPlan(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO items VALUES (1, 'a')");

        const string explain = "EXPLAIN SELECT name FROM items WHERE id = 1 ORDER BY name LIMIT 5";
        var row = db.ExecuteQuery(explain).Single();

        Assert.Equal(1, Convert.ToInt32(row["version"]));
        Assert.Equal("json", Convert.ToString(row["format"]));

        var json = Convert.ToString(row["plan"])!;
        Assert.Contains("\"Operator\":\"Project\"", json);
        Assert.Contains("\"Operator\":\"Filter\"", json);
        Assert.Contains("\"Operator\":\"Sort\"", json);
        Assert.Contains("\"Operator\":\"Limit\"", json);
        Assert.Contains("\"Operator\":\"Scan\"", json);
        Assert.Contains("\"Target\":\"items\"", json);

        // Deterministic for the same statement.
        Assert.Equal(json, Convert.ToString(db.ExecuteQuery(explain).Single()["plan"]));
    }

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(Path.Combine(this._root, "explain.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(Path.Combine(this._root, "explain_dir"), "pw");

        this._opened.Add(db);
        return db;
    }
}