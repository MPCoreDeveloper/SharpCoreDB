// <copyright file="SingleFileSurfaceParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The two single-file surface inconsistencies of issue #1061, pinned on both storage layouts: the primary key's own
/// index is one catalogue index with a name of its own (so two tables' keys no longer collide as `id`), and
/// <see cref="IDatabase.ExecuteQueryStruct"/> / <see cref="IDatabase.ExecuteBatchPrepared"/> answer on single-file
/// storage exactly as they do on directory storage.
/// </summary>
public sealed class SingleFileSurfaceParityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_1061_{Guid.NewGuid():N}");

    public SingleFileSurfaceParityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Layouts => new() { "directory", "single-file" };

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
            // Best-effort cleanup of a temp directory.
        }
    }

    /// <summary>
    /// The issue's own repro: two tables whose key column is called `id` and a vector index. The key of each table is
    /// one row, named after the table, so a consumer keyed by `index_name` keeps both.
    /// </summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void InformationSchemaIndexes_KeyOfEveryTable_IsOneIndexNamedAfterTheTable(string layout)
    {
        var db = Open(layout, "issue_repro");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE trips (id TEXT PRIMARY KEY, v VECTOR(3), started DATETIME, note TEXT)");
        db.ExecuteSQL("CREATE TABLE plain (id TEXT PRIMARY KEY, n INTEGER, note TEXT)");
        db.ExecuteSQL("CREATE VECTOR INDEX idx_trips_v ON trips (v) USING HNSW");

        var rows = IndexRows(
            db,
            "SELECT table_name, index_name, column_name, index_type FROM information_schema.indexes " +
            "ORDER BY table_name, index_name");

        Assert.Equal(
            [
                "plain|plain_pkey|id|BTREE",
                "trips|idx_trips_v|v|HNSW",
                "trips|trips_pkey|id|BTREE",
            ],
            rows);

        // No index name is reported for two tables: `id:BTREE | id:BTREE | idx_trips_v:HNSW` was the report.
        var names = rows.Select(static row => row.Split('|')[1]).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>The single-file catalogue answer is the directory answer, row for row.</summary>
    [Fact]
    public void InformationSchemaIndexes_SingleFile_MatchesDirectoryStorage()
    {
        var directory = ReadIndexRows("directory", "parity_directory");
        var singleFile = ReadIndexRows("single-file", "parity_single");

        Assert.Equal(directory, singleFile);
        Assert.NotEmpty(singleFile);
    }

    /// <summary>A declared key keeps `is_primary = YES` on its own row only, under the new name.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void InformationSchemaIndexes_IsPrimary_MarksTheKeysOwnRow(string layout)
    {
        var db = Open(layout, "is_primary");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("CREATE INDEX ix_notes_id ON notes (id)");

        var rows = IndexRows(
            db,
            "SELECT index_name, is_primary FROM information_schema.indexes " +
            "WHERE table_name = 'notes' ORDER BY index_name");

        Assert.Equal(["ix_notes_id|NO", "notes_pkey|YES"], rows);
    }

    /// <summary>A composite key is still one index over both key columns, under the same name.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void InformationSchemaIndexes_CompositeKey_IsOneIndexOverEveryKeyColumn(string layout)
    {
        var db = Open(layout, "composite");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE pairs (a INTEGER, b INTEGER, note TEXT, PRIMARY KEY (a, b))");

        var rows = IndexRows(
            db,
            "SELECT index_name, column_name, is_primary FROM information_schema.indexes " +
            "WHERE table_name = 'pairs' ORDER BY column_name");

        Assert.Equal(["pairs_pkey|a|YES", "pairs_pkey|b|YES"], rows);
    }

    /// <summary>The v2 struct reader answers on single-file storage as it does on directory storage.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteQueryStruct_PointLookup_ReturnsTheMatchingRow(string layout)
    {
        var db = Open(layout, "struct_lookup");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE docs (name TEXT, email TEXT, age INTEGER, score REAL, data TEXT)");
        db.ExecuteSQL("INSERT INTO docs VALUES ('User0', 'u0@x.com', 30, 1.5, 'payload0')");
        db.ExecuteSQL("INSERT INTO docs VALUES ('User1', 'u1@x.com', 31, 2.5, 'payload1')");

        var rows = db.ExecuteQueryStruct(
            "SELECT * FROM docs WHERE name = @name",
            new Dictionary<string, object?> { ["@name"] = "User1" }).ToList();

        var row = Assert.Single(rows);
        var columns = row.GetColumnNames();
        Assert.Equal("User1", row.GetValueBoxed(Array.IndexOf(columns, "name")));
        Assert.Equal("u1@x.com", row.GetValueBoxed(Array.IndexOf(columns, "email")));
    }

    /// <summary>A literal WHERE, a full scan and LIMIT behave the same on both layouts.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteQueryStruct_LiteralWhere_FullScanAndLimit_Match(string layout)
    {
        var db = Open(layout, "struct_scan");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'Alice')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'Bob')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'Carol')");

        var literal = db.ExecuteQueryStruct("SELECT * FROM t WHERE id = 2").ToList();
        Assert.Equal("Bob", literal[0].GetValueBoxed(Array.IndexOf(literal[0].GetColumnNames(), "name")));

        Assert.Equal(3, db.ExecuteQueryStruct("SELECT * FROM t").ToList().Count);
        Assert.Single(db.ExecuteQueryStruct("SELECT * FROM t WHERE id = 1 LIMIT 1").ToList());
        Assert.Empty(db.ExecuteQueryStruct(
            "SELECT * FROM t WHERE name = @name",
            new Dictionary<string, object?> { ["@name"] = "Missing" }));
    }

    /// <summary>The ORDER BY refusal is the same on single-file storage as on directory storage.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteQueryStruct_OrderByPlan_ThrowsNotSupported(string layout)
    {
        var db = Open(layout, "struct_orderby");
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'Alice')");

        Assert.Throws<NotSupportedException>(
            () => db.ExecuteQueryStruct("SELECT * FROM t WHERE id = 1 ORDER BY name").ToList());
    }

    /// <summary>The prepared UPDATE batch applies every parameter set on both layouts.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteBatchPrepared_Update_AppliesEveryParameterSet(string layout)
    {
        var db = Open(layout, "prepared_update");
        using var _ = Close(db);
        CreateDocs(db);
        for (var i = 0; i < 20; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO docs (id, name, score) VALUES (@id, @name, @score)",
                new Dictionary<string, object?> { ["@id"] = i, ["@name"] = $"U{i}", ["@score"] = 0.0 });
        }

        var parameterSets = new List<Dictionary<string, object?>>(20);
        for (var i = 0; i < 20; i++)
        {
            parameterSets.Add(new Dictionary<string, object?> { ["@score"] = i * 2.0, ["@id"] = i });
        }

        var affected = db.ExecuteBatchPrepared("UPDATE docs SET score = @score WHERE id = @id", parameterSets);

        Assert.Equal(20, affected);
        for (var i = 0; i < 20; i++)
        {
            var row = Assert.Single(db.ExecuteQuery(
                "SELECT score FROM docs WHERE id = @id", new Dictionary<string, object?> { ["@id"] = i }));
            Assert.Equal(i * 2.0, Convert.ToDouble(row["score"]));
        }
    }

    /// <summary>The prepared DELETE batch removes every parameter set's row on both layouts.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteBatchPrepared_Delete_RemovesEveryParameterSet(string layout)
    {
        var db = Open(layout, "prepared_delete");
        using var _ = Close(db);
        CreateDocs(db);
        for (var i = 0; i < 10; i++)
        {
            db.ExecuteSQL(
                "INSERT INTO docs (id, name, score) VALUES (@id, @name, @score)",
                new Dictionary<string, object?> { ["@id"] = i, ["@name"] = $"U{i}", ["@score"] = 0.0 });
        }

        var parameterSets = new List<Dictionary<string, object?>>(10);
        for (var i = 0; i < 10; i++)
        {
            parameterSets.Add(new Dictionary<string, object?> { ["@id"] = i });
        }

        var affected = db.ExecuteBatchPrepared("DELETE FROM docs WHERE id = @id", parameterSets);

        Assert.Equal(10, affected);
        Assert.Empty(db.ExecuteQuery("SELECT id FROM docs"));
    }

    /// <summary>A template whose values are not parameters is refused the same way on both layouts.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteBatchPrepared_NonParameterTemplate_ThrowsArgumentException(string layout)
    {
        var db = Open(layout, "prepared_refusal");
        using var _ = Close(db);
        CreateDocs(db);
        db.ExecuteSQL("INSERT INTO docs (id, name, score) VALUES (0, 'U0', 1.0)");

        var parameterSets = new List<Dictionary<string, object?>> { new() { ["@score"] = 2.0, ["@id"] = 0 } };
        Assert.Throws<ArgumentException>(
            () => db.ExecuteBatchPrepared("UPDATE docs SET score = 2.0 WHERE id = @id", parameterSets));

        var deleteSets = new List<Dictionary<string, object?>> { new() { ["@id"] = 0 } };
        Assert.Throws<ArgumentException>(() => db.ExecuteBatchPrepared("DELETE FROM docs WHERE id = 0", deleteSets));
    }

    /// <summary>A parameter set missing a template parameter is refused before any row is written.</summary>
    [Theory]
    [MemberData(nameof(Layouts))]
    public void ExecuteBatchPrepared_MissingParameter_ThrowsAndWritesNothing(string layout)
    {
        var db = Open(layout, "prepared_missing");
        using var _ = Close(db);
        CreateDocs(db);
        db.ExecuteSQL("INSERT INTO docs (id, name, score) VALUES (1, 'U1', 1.0)");
        db.ExecuteSQL("INSERT INTO docs (id, name, score) VALUES (2, 'U2', 2.0)");

        var parameterSets = new List<Dictionary<string, object?>>
        {
            new() { ["@score"] = 9.0, ["@id"] = 1 },
            new() { ["@id"] = 2 },
        };

        Assert.Throws<ArgumentException>(
            () => db.ExecuteBatchPrepared("UPDATE docs SET score = @score WHERE id = @id", parameterSets));

        // The first set's row is untouched: every set was validated before the first statement ran.
        var row = Assert.Single(db.ExecuteQuery("SELECT score FROM docs WHERE id = 1"));
        Assert.Equal(1.0, Convert.ToDouble(row["score"]));
    }

    /// <summary>Creates the table the prepared-batch cases run against.</summary>
    /// <param name="db">The database to create it in.</param>
    private static void CreateDocs(IDatabase db) =>
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL)");

    /// <summary>Opens a database on the requested layout; the file extension picks single-file storage.</summary>
    /// <param name="layout">The layout name from <see cref="Layouts"/>.</param>
    /// <param name="name">The database name, unique per test case.</param>
    /// <returns>The open database.</returns>
    private IDatabase Open(string layout, string name) =>
        _factory.Create(Path.Combine(_root, layout == "single-file" ? $"{name}.scdb" : name), "pw");

    /// <summary>Reads the issue's catalogue query from a fresh database on the requested layout.</summary>
    /// <param name="layout">The layout name.</param>
    /// <param name="name">The database name.</param>
    /// <returns>The projected rows, one string per row, in catalogue order.</returns>
    private List<string> ReadIndexRows(string layout, string name)
    {
        var db = Open(layout, name);
        using var _ = Close(db);
        db.ExecuteSQL("CREATE TABLE trips (id TEXT PRIMARY KEY, v VECTOR(3), started DATETIME, note TEXT)");
        db.ExecuteSQL("CREATE TABLE plain (id TEXT PRIMARY KEY, n INTEGER, note TEXT)");
        db.ExecuteSQL("CREATE VECTOR INDEX idx_trips_v ON trips (v) USING HNSW");
        return IndexRows(
            db,
            "SELECT table_name, index_name, column_name, index_type FROM information_schema.indexes " +
            "ORDER BY table_name, index_name");
    }

    /// <summary>Runs a catalogue query and joins each row's values with '|'.</summary>
    /// <param name="db">The database to query.</param>
    /// <param name="sql">The catalogue query.</param>
    /// <returns>The rows as text, in the order the query returned them.</returns>
    private static List<string> IndexRows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static row => string.Join("|", row.Values))];

    /// <summary>
    /// Releases a database at the end of a test: <see cref="IDatabase"/> is not declared <see cref="IDisposable"/>,
    /// but every implementation is.
    /// </summary>
    /// <param name="database">The database to release.</param>
    /// <returns>The handle the <c>using</c> statement disposes.</returns>
    private static IDisposable Close(IDatabase database) => new Closer(database);

    /// <summary>The <see cref="IDisposable"/> wrapper <see cref="Close"/> hands a <c>using</c> statement.</summary>
    /// <param name="database">The database to release.</param>
    private sealed class Closer(IDatabase database) : IDisposable
    {
        /// <summary>Closes the database.</summary>
        public void Dispose() => (database as IDisposable)?.Dispose();
    }
}
