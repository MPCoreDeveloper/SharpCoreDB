// <copyright file="CreateVectorIndexIfNotExistsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #1056 finding 3 — <c>CREATE VECTOR INDEX IF NOT EXISTS</c> is the idempotent form of the statement.
/// <para>
/// Schema bootstrap that runs on every start used to fail on its second run with
/// <c>InvalidOperationException: CREATE VECTOR INDEX requires: CREATE VECTOR INDEX name ON table(column) …</c> — a
/// message about the shape of the statement, which is not what was wrong with it. <c>CREATE INDEX</c> and
/// <c>CREATE TABLE</c> already accept the clause; the vector statement now reads it the same way: an index the table
/// already declares makes the statement a no-op, and a missing one is created.
/// </para>
/// </summary>
public sealed class CreateVectorIndexIfNotExistsTests : IDisposable
{
    private const string Table = "t";
    private const string Column = "embedding";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_VectorIfNotExists_{Guid.NewGuid():N}");
    private readonly string _singleFilePath;
    private readonly ServiceProvider _provider;
    private readonly VectorQueryOptimizer _optimizer = new(new VectorIndexManager(new VectorSearchOptions()));
    private readonly IVectorQueryOptimizer _scoped;
    private IDatabase? _database;
    private IDatabase? _singleFileDatabase;

    /// <summary>Registers the engine and a scoped optimizer the test can interrogate.</summary>
    public CreateVectorIndexIfNotExistsTests()
    {
        _singleFilePath = _path + ".scdb";
        _provider = new ServiceCollection()
            .AddSharpCoreDB()
            .AddVectorSupport()
            .BuildServiceProvider();
        _scoped = _optimizer.CreateScoped("if-not-exists");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        (_database as IDisposable)?.Dispose();
        (_singleFileDatabase as IDisposable)?.Dispose();
        _provider.Dispose();

        try
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }

            if (File.Exists(_singleFilePath))
            {
                File.Delete(_singleFilePath);
            }
        }
        catch (IOException)
        {
            // A leaked temp directory must not fail the suite.
        }
    }

    [Fact]
    public void IfNotExists_OnAMissingIndex_CreatesIt()
    {
        var db = SeededDatabase();

        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");

        Assert.True(_scoped.CanOptimize(Table, Column, "VEC_DISTANCE_COSINE", 1));
        Assert.Single(VectorDefinitions(db));
        AssertNearestRowIsFirst(db);
    }

    [Fact]
    public void IfNotExists_WhenTheIndexAlreadyExists_IsANoOp()
    {
        var db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");

        // The second run of the same bootstrap statement: no error, one definition, and the live index still answers.
        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");

        Assert.True(_scoped.CanOptimize(Table, Column, "VEC_DISTANCE_COSINE", 1));
        Assert.Single(VectorDefinitions(db));
        AssertNearestRowIsFirst(db);
    }

    [Fact]
    public void IfNotExists_AfterADrop_CreatesTheIndexAgain()
    {
        var db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");
        db.ExecuteSQL("DROP VECTOR INDEX ix_t_embedding ON t");

        Assert.False(_scoped.CanOptimize(Table, Column, "VEC_DISTANCE_COSINE", 1));
        Assert.Empty(VectorDefinitions(db));

        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");

        Assert.True(_scoped.CanOptimize(Table, Column, "VEC_DISTANCE_COSINE", 1));
        Assert.Single(VectorDefinitions(db));
        AssertNearestRowIsFirst(db);
    }

    [Fact]
    public void WithoutIfNotExists_RepeatedCreate_StillReplacesTheDefinition()
    {
        // The clause is the idempotent spelling, not a change to the plain form: a second declaration still registers
        // (replacing the same-named definition) and rebuilds, as it always did.
        var db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX ix_t_embedding ON t (embedding) USING FLAT");
        db.ExecuteSQL("CREATE VECTOR INDEX ix_t_embedding ON t (embedding) USING HNSW");

        var definition = Assert.Single(VectorDefinitions(db));
        Assert.Equal("HNSW", definition.Algorithm);
        Assert.True(_scoped.CanOptimize(Table, Column, "VEC_DISTANCE_COSINE", 1));
    }

    [Fact]
    public void IfNotExists_WithAMalformedClause_StillRefusesTheStatement()
    {
        // Skipping the body for an existing index must not hide a typo: the USING list is read before the no-op test.
        var db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING DISKANN");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(
            "CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) " +
            "USING DISKANN(max_neighbours = 64)"));

        Assert.Contains("max_neighbours", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IfNotExists_OnASingleFileDatabase_IsIdempotent()
    {
        // The declaration lives in the .scdb catalog block, not a table directory: the clause has to read the same
        // answer back on that layout too.
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        var db = factory.Create(_singleFilePath, "pw", isReadOnly: false, config: new DatabaseConfig());
        _singleFileDatabase = db;
        db.SetVectorQueryOptimizer(_optimizer.CreateScoped("if-not-exists-single-file"));
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, embedding VECTOR(3))");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('a', '[1,0,0]')");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('b', '[0,1,0]')");

        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");
        db.ExecuteSQL("CREATE VECTOR INDEX IF NOT EXISTS ix_t_embedding ON t (embedding) USING FLAT");

        Assert.Single(VectorDefinitions(db));
        var rows = db.ExecuteQuery("SELECT id FROM t ORDER BY vec_distance_cosine(embedding, '[1,0,0]') LIMIT 2");
        Assert.Equal(["a", "b"], rows.Select(row => Convert.ToString(row["id"])).ToArray());
    }

    /// <summary>Creates the table and three rows, and installs the scoped optimizer the assertions read.</summary>
    /// <returns>The open database; the test class disposes it.</returns>
    private IDatabase SeededDatabase()
    {
        if (_database is not null)
        {
            return _database;
        }

        var factory = _provider.GetRequiredService<DatabaseFactory>();
        var db = factory.Create(_path, "pw", isReadOnly: false, config: new DatabaseConfig());
        db.SetVectorQueryOptimizer(_scoped);
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, embedding VECTOR(3))");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('a', '[1,0,0]')");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('b', '[0,1,0]')");
        db.ExecuteSQL("INSERT INTO t (id, embedding) VALUES ('c', '[0.7071,0.7071,0]')");

        _database = db;
        return db;
    }

    /// <summary>Lists the vector definitions the table declares — the catalogue's view of "does it exist".</summary>
    /// <param name="db">The open database.</param>
    /// <returns>The vector definitions.</returns>
    private static List<PersistedIndexDto> VectorDefinitions(IDatabase db)
    {
        Assert.True(db.TryGetTable(Table, out var table));
        return table.RegisteredIndexDefinitions
            .Where(definition => definition.Kind == PersistedIndexDto.VectorKind)
            .ToList();
    }

    /// <summary>Asserts the answer the rows and the cosine metric give: <c>a</c>, <c>c</c>, <c>b</c>.</summary>
    /// <param name="db">The open database.</param>
    private static void AssertNearestRowIsFirst(IDatabase db)
    {
        var rows = db.ExecuteQuery("SELECT id FROM t ORDER BY vec_distance_cosine(embedding, '[1,0,0]') LIMIT 3");

        Assert.Equal(["a", "c", "b"], rows.Select(row => Convert.ToString(row["id"])).ToArray());
    }
}

