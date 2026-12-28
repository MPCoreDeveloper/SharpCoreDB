// <copyright file="ScopedVectorOptimizerRegistrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #1056 finding 3 — a host with several databases can install one scoped optimizer per database through public
/// API (<see cref="IDatabase.SetVectorQueryOptimizer"/>).
/// <para>
/// The optimizer <c>AddVectorSupport()</c> registers is a process-wide singleton, and the only setter that attached one
/// to a parser was internal — so a host opening one database per integration-test fixture could not scope indexes.
/// Two databases that both declare an index on <c>t.embedding</c> ended up sharing one registry entry. These tests
/// install a scoped optimizer per database the way such a host does and check that each database answers from its own.
/// </para>
/// </summary>
public sealed class ScopedVectorOptimizerRegistrationTests : IDisposable
{
    private const string Query = "SELECT id FROM t ORDER BY vec_distance_cosine(embedding, '[1,0,0,0]') LIMIT 1";

    private readonly List<string> _roots = [];
    private readonly List<IDatabase> _databases = [];
    private readonly VectorQueryOptimizer _optimizer = new(new VectorIndexManager(new VectorSearchOptions()));
    private readonly ServiceProvider _provider;

    /// <summary>Registers the engine only: the optimizers in these tests come from the host, not from DI.</summary>
    public ScopedVectorOptimizerRegistrationTests()
    {
        _provider = new ServiceCollection()
            .AddSharpCoreDB()
            .BuildServiceProvider();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var database in _databases)
        {
            (database as IDisposable)?.Dispose();
        }

        _provider.Dispose();

        foreach (var root in _roots)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
                else if (File.Exists(root))
                {
                    File.Delete(root);
                }
            }
            catch (IOException)
            {
                // A leaked temp database must not fail the suite.
            }
        }
    }

    [Fact]
    public void DirectoryDatabases_WithDifferentScopedOptimizers_EachAnswerFromTheirOwnIndex()
    {
        var (db1, db1Optimizer) = Open("one", singleFile: false);
        var (db2, db2Optimizer) = Open("two", singleFile: false);

        // The same table, column and index name in both databases, with the vectors swapped: whichever index answers
        // decides which row comes back.
        Index(db1, first: "[1,0,0,0]", second: "[0,1,0,0]");
        Index(db2, first: "[0,1,0,0]", second: "[1,0,0,0]");

        Assert.True(db1Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));
        Assert.True(db2Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));
        Assert.Equal("k1", NearestId(db1));
        Assert.Equal("k2", NearestId(db2));
    }

    [Fact]
    public void DirectoryDatabases_AnIndexInOneDatabaseIsInvisibleToTheOther()
    {
        var (db1, db1Optimizer) = Open("one", singleFile: false);
        var (db2, db2Optimizer) = Open("two", singleFile: false);

        Seed(db1, first: "[1,0,0,0]", second: "[0,1,0,0]");
        Seed(db2, first: "[1,0,0,0]", second: "[0,1,0,0]");
        db2.ExecuteSQL("CREATE VECTOR INDEX ix_t_embedding ON t (embedding) USING FLAT");

        Assert.True(db2Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));
        Assert.False(db1Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));

        // The database without an index still answers — from the scan.
        Assert.Equal("k1", NearestId(db1));
    }

    [Fact]
    public void SingleFileDatabases_WithDifferentScopedOptimizers_EachAnswerFromTheirOwnIndex()
    {
        var (db1, db1Optimizer) = Open("one", singleFile: true);
        var (db2, db2Optimizer) = Open("two", singleFile: true);

        Index(db1, first: "[1,0,0,0]", second: "[0,1,0,0]");
        Index(db2, first: "[0,1,0,0]", second: "[1,0,0,0]");

        Assert.True(db1Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));
        Assert.True(db2Optimizer.CanOptimize("t", "embedding", "VEC_DISTANCE_COSINE", 1));
        Assert.Equal("k1", NearestId(db1));
        Assert.Equal("k2", NearestId(db2));
    }

    /// <summary>
    /// Opens a fresh database of the requested layout and installs a scoped optimizer for it, as a host with several
    /// databases does through the public registration path.
    /// </summary>
    /// <param name="name">A name that tells the two databases of one test apart.</param>
    /// <param name="singleFile">Whether to open the <c>.scdb</c> layout instead of the directory layout.</param>
    /// <returns>The database and the optimizer installed on it.</returns>
    private (IDatabase Database, IVectorQueryOptimizer Optimizer) Open(string name, bool singleFile)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"SCDB_Scoped_{name}_{Guid.NewGuid():N}{(singleFile ? ".scdb" : string.Empty)}");
        _roots.Add(path);

        var factory = _provider.GetRequiredService<DatabaseFactory>();
        var database = factory.Create(path, "pw", isReadOnly: false, config: new DatabaseConfig());
        _databases.Add(database);

        // One process-wide optimizer whose scoped views are what each database gets — the shape the issue asks for:
        // were the scope ignored, the two databases of a test would share one index registry.
        var scoped = _optimizer.CreateScoped(name);
        database.SetVectorQueryOptimizer(scoped);
        return (database, scoped);
    }

    /// <summary>Creates the table and the two rows, then declares the vector index over them.</summary>
    /// <param name="db">The database.</param>
    /// <param name="first">The vector stored for <c>k1</c>.</param>
    /// <param name="second">The vector stored for <c>k2</c>.</param>
    private static void Index(IDatabase db, string first, string second)
    {
        Seed(db, first, second);
        db.ExecuteSQL("CREATE VECTOR INDEX ix_t_embedding ON t (embedding) USING FLAT");
    }

    /// <summary>Creates the table and the two rows.</summary>
    /// <param name="db">The database.</param>
    /// <param name="first">The vector stored for <c>k1</c>.</param>
    /// <param name="second">The vector stored for <c>k2</c>.</param>
    private static void Seed(IDatabase db, string first, string second)
    {
        db.ExecuteSQL("CREATE TABLE t (id TEXT PRIMARY KEY, embedding VECTOR(4))");
        db.ExecuteSQL($"INSERT INTO t (id, embedding) VALUES ('k1', '{first}')");
        db.ExecuteSQL($"INSERT INTO t (id, embedding) VALUES ('k2', '{second}')");
    }

    /// <summary>Runs the top-1 query and returns the id it answered with.</summary>
    /// <param name="db">The database.</param>
    /// <returns>The nearest row's id.</returns>
    private static string NearestId(IDatabase db)
    {
        var rows = db.ExecuteQuery(Query);
        return Convert.ToString(rows[0]["id"], System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
