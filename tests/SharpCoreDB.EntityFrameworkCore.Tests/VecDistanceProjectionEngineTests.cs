// <copyright file="VecDistanceProjectionEngineTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using SharpCoreDB.EntityFrameworkCore.Storage;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #1034, on the raw engine: a SELECT item that computes <c>VEC_DISTANCE_COSINE(column, [vector])</c> was not
/// recognised as an expression by the SELECT-list projection, so the statement silently fell back to the whole scanned
/// row — the aliased distance column was missing and <c>ORDER BY vec_distance_*(…)</c> had nothing to sort on.
/// </summary>
public sealed class VecDistanceProjectionEngineTests : IDisposable
{
    private readonly string _root;

    public VecDistanceProjectionEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-engine1034-{Guid.NewGuid():N}");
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
        catch
        {
            // cleanup best-effort
        }
    }

    /// <summary>The engine database behind an EF context, seeded with the three Docs rows of the issue.</summary>
    private IDatabase CreateSeededDatabase()
    {
        var options = new DbContextOptionsBuilder<VectorContext>()
            .UseSharpCoreDB($"Data Source={Path.Combine(_root, $"vec_{Guid.NewGuid():N}.scdb")};Password=Vector123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        var context = new VectorContext(options);
        var connection = (SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        var db = connection.DbInstance!;

        db.ExecuteSQL("CREATE TABLE Docs (Id INTEGER PRIMARY KEY, Title TEXT, Embedding VECTOR(3))");
        db.ExecuteSQL("INSERT INTO Docs (Id, Title, Embedding) VALUES (1, 'a', [1, 0, 0])");
        db.ExecuteSQL("INSERT INTO Docs (Id, Title, Embedding) VALUES (2, 'b', [0, 1, 0])");
        db.ExecuteSQL("INSERT INTO Docs (Id, Title, Embedding) VALUES (3, 'c', [0.9, 0.1, 0])");
        return db;
    }

    private static double Distance(IDictionary<string, object> row, string column)
    {
        Assert.True(row.ContainsKey(column), $"The row has no '{column}' key; keys: [{string.Join(", ", row.Keys)}]");
        var value = row[column];
        Assert.IsType<double>(value);   // the engine's distance functions answer a real
        return (double)value;
    }

    [Fact]
    public void SelectList_EvaluatesTheDistanceColumn_WithAnAlias()
    {
        var db = CreateSeededDatabase();

        var rows = db.ExecuteQuery("SELECT Id, VEC_DISTANCE_COSINE(Embedding, [1, 0, 0]) AS d FROM Docs ORDER BY Id");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(r => Convert.ToInt64(r["Id"])).ToArray());
        foreach (var row in rows)
        {
            Assert.True(row.ContainsKey("d"), $"The row has no 'd' key; keys: [{string.Join(", ", row.Keys)}]");
            Assert.Equal(2, row.Count);
        }

        // Cosine distance is 1 - cosine: identical → 0, orthogonal → 1, [0.9, 0.1, 0] → 1 - 0.993884 ≈ 0.006116.
        Assert.Equal(0.0, Distance(rows[0], "d"), 5);
        Assert.Equal(1.0, Distance(rows[1], "d"), 5);
        Assert.Equal(0.006116, Distance(rows[2], "d"), 4);
    }

    [Fact]
    public void SelectList_SingleDistanceItem_IsProjected()
    {
        var db = CreateSeededDatabase();

        var rows = db.ExecuteQuery("SELECT VEC_DISTANCE_COSINE(Embedding, [1, 0, 0]) AS d FROM Docs ORDER BY Id");

        Assert.Equal(3, rows.Count);
        foreach (var row in rows)
        {
            Assert.Single(row);
            Assert.True(row.ContainsKey("d"), $"The row has no 'd' key; keys: [{string.Join(", ", row.Keys)}]");
        }

        Assert.Equal(0.0, Distance(rows[0], "d"), 5);
        Assert.Equal(1.0, Distance(rows[1], "d"), 5);
    }

    [Fact]
    public void OrderByDistance_WithLimit_ReturnsTheNearestRows()
    {
        var db = CreateSeededDatabase();

        var rows = db.ExecuteQuery(
            "SELECT Id FROM Docs ORDER BY VEC_DISTANCE_COSINE(Embedding, [1, 0, 0]) LIMIT 2");

        Assert.Equal(new long[] { 1, 3 }, rows.Select(r => Convert.ToInt64(r["Id"])).ToArray());
    }
}
