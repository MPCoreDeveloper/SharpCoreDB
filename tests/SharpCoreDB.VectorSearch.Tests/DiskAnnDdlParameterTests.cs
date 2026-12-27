// <copyright file="DiskAnnDdlParameterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Issue #960 — <c>USING DISKANN ( max_neighbors = 64, … )</c>: the statement that declared the index configures it.
/// <para>
/// Up to this build the parameter list was parsed and thrown away, so a user who wrote
/// <c>USING DISKANN(max_neighbors = 64)</c> silently got a graph built with 32 — and a typo
/// (<c>max_neighbours</c>) was accepted just as silently. These tests pin the three halves of the fix: the statement
/// reads and refuses the list, the definition carries the canonical map across a close/reopen, and the graph that is
/// built reports the values the statement named (or the configured defaults when it named none).
/// </para>
/// </summary>
public sealed class DiskAnnDdlParameterTests : IDisposable
{
    private readonly DiskAnnDdlActivity _activity = new();
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DiskAnnDdl_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    /// <summary>Registers vector support exactly as a host application would, with an optimizer that records the calls.</summary>
    public DiskAnnDdlParameterTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new RecordingVectorOptimizer(real, _activity));

        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var db in _opened)
        {
            (db as IDisposable)?.Dispose();
        }

        _provider.Dispose();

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

    [Fact]
    public void CreateVectorIndex_UsingDiskAnnWithParameters_RecordsTheCanonicalMapAndHandsItToTheBuild()
    {
        var db = Open("directory");
        Seed(db);

        // Keys are written in a mixed case with hand-made spacing: the canonical map is lower-case and sorted.
        db.ExecuteSQL(
            "CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) " +
            "USING DISKANN(MAX_NEIGHBORS = 64,   query_list_size=200)");

        Assert.True(db.TryGetTable("docs", out var table));
        var definition = Assert.Single(table.RegisteredIndexDefinitions);
        Assert.Equal("DISKANN", definition.Algorithm);
        Assert.NotNull(definition.Parameters);
        Assert.Equal(["max_neighbors", "query_list_size"], definition.Parameters!.Keys.ToArray());
        Assert.Equal("64", definition.Parameters["max_neighbors"]);
        Assert.Equal("200", definition.Parameters["query_list_size"]);

        // The definition is not decoration: the same map reached the build.
        Assert.Equal(1, _activity.Builds);
        Assert.NotNull(_activity.LastParameters);
        Assert.Equal("64", _activity.LastParameters!["max_neighbors"]);
        Assert.Equal("200", _activity.LastParameters["query_list_size"]);
    }

    [Fact]
    public void CreateVectorIndex_UsingDiskAnnWithoutParameters_KeepsTheDefaultsAndRecordsNoMap()
    {
        var db = Open("directory");
        Seed(db);

        db.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN");

        Assert.True(db.TryGetTable("docs", out var table));
        var definition = Assert.Single(table.RegisteredIndexDefinitions);
        Assert.Equal("DISKANN", definition.Algorithm);

        // An absent knob means the documented default, never a guess — so the build is handed no map at all.
        Assert.Null(definition.Parameters);
        Assert.Equal(1, _activity.Builds);
        Assert.Null(_activity.LastParameters);
    }

    [Fact]
    public void CreateVectorIndex_UsingHnswAndFlat_KeepTheirBehaviourWithAParenthesisedList()
    {
        var db = Open("directory");
        Seed(db);

        // Issue #960 keeps the change to DISKANN; HNSW and FLAT still accept the statement they always accepted.
        db.ExecuteSQL("CREATE VECTOR INDEX vx_hnsw ON docs(embedding) USING HNSW(M = 16)");
        Assert.True(db.TryGetTable("docs", out var table));
        Assert.Equal("HNSW", table.RegisteredIndexDefinitions.Single().Algorithm);

        db.ExecuteSQL("DROP VECTOR INDEX vx_hnsw ON docs");
        db.ExecuteSQL("CREATE VECTOR INDEX vx_flat ON docs(embedding) USING FLAT");
        Assert.Equal("FLAT", table.RegisteredIndexDefinitions.Single().Algorithm);
    }

    [Theory]
    [InlineData("max_neighbours = 64", "max_neighbours")]
    [InlineData("max_neighbors = many", "max_neighbors")]
    [InlineData("max_neighbors = 64.5", "max_neighbors")]
    [InlineData("max_neighbors = 3", "max_neighbors")]
    [InlineData("max_neighbors = 257", "max_neighbors")]
    [InlineData("construction_list_size = 9", "construction_list_size")]
    [InlineData("construction_list_size = 10001", "construction_list_size")]
    [InlineData("query_list_size = 9", "query_list_size")]
    [InlineData("query_list_size = 10001", "query_list_size")]
    [InlineData("alpha = 0.9", "alpha")]
    [InlineData("alpha = NaN", "alpha")]
    [InlineData("build_passes = 0", "build_passes")]
    [InlineData("target_recall = 0", "target_recall")]
    [InlineData("target_recall = 1.5", "target_recall")]
    [InlineData("max_neighbors 64", "max_neighbors")]
    [InlineData("max_neighbors = 64,", "empty entry")]
    public void CreateVectorIndex_BadDiskAnnParameter_IsRefusedByNameAndRegistersNothing(string list, string named)
    {
        var db = Open("directory");
        Seed(db);

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL($"CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN({list})"));

        Assert.Contains(named, refusal.Message, StringComparison.OrdinalIgnoreCase);

        // Nothing was registered and nothing was built: a refused statement leaves no half-index behind.
        Assert.True(db.TryGetTable("docs", out var table));
        Assert.Empty(table.RegisteredIndexDefinitions);
        Assert.Equal(0, _activity.Builds);
    }

    [Fact]
    public void CreateVectorIndex_UnterminatedDiskAnnList_IsRefused()
    {
        var db = Open("directory");
        Seed(db);

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) USING DISKANN(max_neighbors = 64"));

        Assert.Contains("closing parenthesis", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(db.TryGetTable("docs", out var table));
        Assert.Empty(table.RegisteredIndexDefinitions);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Definition_CarriesItsParametersAcrossCloseAndReopen(string mode)
    {
        var path = NewPath(mode);

        var first = _factory.Create(path, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL(
                "CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) " +
                "USING DISKANN(max_neighbors = 64, query_list_size = 200, alpha = 1.4)");
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        var second = _factory.Create(path, "pw");
        try
        {
            // The map is the reopened definition's own data — nothing re-parses the stored SQL to recover it.
            Assert.True(second.TryGetTable("docs", out var table));
            var definition = Assert.Single(table.RegisteredIndexDefinitions);
            Assert.Equal("DISKANN", definition.Algorithm);
            Assert.NotNull(definition.Parameters);
            Assert.Equal(["alpha", "max_neighbors", "query_list_size"], definition.Parameters!.Keys.ToArray());
            Assert.Equal("1.4", definition.Parameters["alpha"]);
            Assert.Equal("64", definition.Parameters["max_neighbors"]);
            Assert.Equal("200", definition.Parameters["query_list_size"]);
        }
        finally
        {
            (second as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void BuiltGraph_ReportsTheParametersTheStatementNamed_AndTheRestAsDefaults()
    {
        using var manager = new VectorIndexManager(new VectorSearchOptions());
        var optimizer = new VectorQueryOptimizer(manager);
        var table = new FakeVectorTable(4, 12);

        optimizer.BuildIndex(
            table,
            "docs",
            "embedding",
            "DISKANN",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["max_neighbors"] = "64",
                ["query_list_size"] = "200",
            });

        var graph = Assert.IsType<DiskAnnIndex>(manager.GetIndex("docs", "embedding"));
        Assert.Equal(64, graph.Config.MaxNeighbors);
        Assert.Equal(200, graph.Config.QuerySearchListSize);

        // Absent knobs are the documented defaults, not zeroes.
        Assert.Equal(200, graph.Config.ConstructionSearchListSize);
        Assert.Equal(1.2, graph.Config.Alpha);
        Assert.Equal(2, graph.Config.BuildPasses);
        Assert.Equal(DiskAnnConfig.DefaultTargetRecall, graph.Config.TargetRecall);

        // EXPLAIN names the graph's knobs and the engine that answers with them.
        var plan = optimizer.GetExplainPlan("docs", "embedding");
        Assert.Contains("DiskAnn", plan);
        Assert.Contains("R=64", plan);
        Assert.Contains("L_build=200", plan);
        Assert.Contains("L_search=200", plan);
        Assert.Contains($"{DiskAnnIndex.EngineId}@{DiskAnnIndex.EngineRevision}", plan);
    }

    [Fact]
    public void BareBuild_UsesTheConfiguredVectorSearchOptionsDefaults()
    {
        var options = new VectorSearchOptions
        {
            DefaultDiskAnnMaxNeighbors = 48,
            DefaultDiskAnnQueryListSize = 150,
            DefaultDiskAnnAlpha = 1.4,
            DefaultDiskAnnBuildPasses = 3,
        };
        using var manager = new VectorIndexManager(options);
        var optimizer = new VectorQueryOptimizer(manager);

        optimizer.BuildIndex(new FakeVectorTable(4, 12), "docs", "embedding", "DISKANN");

        var graph = Assert.IsType<DiskAnnIndex>(manager.GetIndex("docs", "embedding"));
        Assert.Equal(48, graph.Config.MaxNeighbors);
        Assert.Equal(150, graph.Config.QuerySearchListSize);
        Assert.Equal(1.4, graph.Config.Alpha);
        Assert.Equal(3, graph.Config.BuildPasses);
    }

    [Fact]
    public void DeclaredKnobs_OverrideTheConfiguredDefaults_AndLeaveTheOthersAlone()
    {
        var options = new VectorSearchOptions { DefaultDiskAnnMaxNeighbors = 48 };
        using var manager = new VectorIndexManager(options);
        var optimizer = new VectorQueryOptimizer(manager);

        optimizer.BuildIndex(
            new FakeVectorTable(4, 12),
            "docs",
            "embedding",
            "DISKANN",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["query_list_size"] = "220" });

        var graph = Assert.IsType<DiskAnnIndex>(manager.GetIndex("docs", "embedding"));
        Assert.Equal(220, graph.Config.QuerySearchListSize);   // declared by the statement
        Assert.Equal(48, graph.Config.MaxNeighbors);           // from the configured options
    }

    [Fact]
    public void DiskAnnConfig_RefusesTheSameOutOfRangeValue_TheStatementRefuses()
    {
        // One bound table for both: the graph itself refuses the value under the same name the DDL would.
        var refusal = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DiskAnnIndex(new DiskAnnConfig { Dimensions = 4, MaxNeighbors = 300 }));

        Assert.Equal("max_neighbors", refusal.ParamName);
    }

    private string NewPath(string mode, string stem = "db")
    {
        var file = $"{stem}_{Guid.NewGuid():N}";
        return mode == "single-file" ? Path.Combine(_root, file + ".scdb") : Path.Combine(_root, file);
    }

    private IDatabase Open(string mode)
    {
        var db = _factory.Create(NewPath(mode), "pw");
        _opened.Add(db);
        return db;
    }

    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR(4))");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (1, [1,0,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (2, [0.8,0.6,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (3, [0,1,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (4, [0,0,1,0])");
    }

}

/// <summary>The calls the engine made to the optimizer, shared across the per-database scoped instances.</summary>
internal sealed class DiskAnnDdlActivity
{
    /// <summary>Gets or sets how many index builds the engine asked for.</summary>
    internal int Builds { get; set; }

    /// <summary>Gets or sets the parameter map of the most recent build — <see langword="null"/> when none was named.</summary>
    internal IReadOnlyDictionary<string, string>? LastParameters { get; set; }
}

/// <summary>
/// Wraps the real optimizer so a test can see what the engine asked it to build — the parameter map included —
/// delegating every call to the real implementation so the graph, the parser and the definition stay real. The activity
/// record is shared with the scoped instances, because the engine scopes one optimizer per database.
/// </summary>
internal sealed class RecordingVectorOptimizer : IVectorQueryOptimizer
{
    private readonly IVectorQueryOptimizer _inner;
    private readonly DiskAnnDdlActivity _activity;

    internal RecordingVectorOptimizer(IVectorQueryOptimizer inner, DiskAnnDdlActivity activity)
    {
        _inner = inner;
        _activity = activity;
    }

    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
        _inner.CanOptimize(tableName, columnName, distanceFunctionName, limit);

    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt) =>
        _inner.ExecuteOptimized(table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt);

    public string GetExplainPlan(string tableName, string columnName) =>
        _inner.GetExplainPlan(tableName, columnName);

    public void BuildIndex(ITable table, string tableName, string columnName, string indexType) =>
        _inner.BuildIndex(table, tableName, columnName, indexType);

    public void BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        string indexType,
        IReadOnlyDictionary<string, string>? parameters)
    {
        _activity.Builds++;
        _activity.LastParameters = parameters;
        _inner.BuildIndex(table, tableName, columnName, indexType, parameters);
    }

    public void DropIndex(string tableName, string columnName) =>
        _inner.DropIndex(tableName, columnName);

    public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
        new RecordingVectorOptimizer(_inner.CreateScoped(databaseScope), _activity);

    public byte[]? TrySerializeIndex(string tableName, string columnName) =>
        _inner.TrySerializeIndex(tableName, columnName);

    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact) =>
        _inner.LoadIndex(table, tableName, columnName, indexType, artifact);

    public VectorIndexIdentity? DescribeEngine(string indexType) =>
        _inner.DescribeEngine(indexType);
}
