// <copyright file="VectorIndexConsistencyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Issue #963 (spec 016 G5 / US4, SC-004): a write keeps the live vector index in step, so an optimised
/// <c>ORDER BY vec_distance_* LIMIT k</c> answers the table as it is now — insert, update and delete of an embedding
/// included — without reopening the database, and never answers from a graph that has fallen behind.
/// <para>
/// The point of these cases is that the answer comes from the <b>index</b>: the recording decorator counts the queries
/// the live index answered, and every case then compares that answer with the scan of the same statement (the index
/// dropped, so the same SQL has to read the rows), so neither side can drift.
/// </para>
/// </summary>
public sealed class VectorIndexConsistencyTests : IDisposable
{
    private const string QueryVectorLiteral = "'[1,0,0,0]'";

    private static readonly string Query =
        $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
        "FROM docs ORDER BY distance";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_VecConsistency_{Guid.NewGuid():N}");
    private readonly VectorWriteActivity _activity = new();
    private readonly ServiceProvider _provider;
    private IDatabase? _db;

    /// <summary>Registers vector support behind a decorator that records what the live index answered.</summary>
    public VectorIndexConsistencyTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        var real = services.BuildServiceProvider().GetRequiredService<IVectorQueryOptimizer>();
        services.AddSingleton<IVectorQueryOptimizer>(new VectorWriteRecordingOptimizer(real, _activity));

        _provider = services.BuildServiceProvider();
    }

    /// <summary>The two storage layouts every case runs on, and the three index engines.</summary>
    public static TheoryData<string, string> Engines => new()
    {
        { "directory", "FLAT" },
        { "directory", "HNSW" },
        { "directory", "DISKANN" },
        { "single-file", "FLAT" },
        { "single-file", "HNSW" },
        { "single-file", "DISKANN" },
    };

    /// <inheritdoc />
    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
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
            // A leaked temp directory must not fail the suite.
        }
    }

    [Fact]
    public void Write_IsReportedToTheOptimizerTheParserDrivesTheTableWith()
    {
        // The wiring behind every case below: the parser attaches its optimizer to the tables it creates, so a SQL write
        // reaches the live index (issue #963, T023).
        var db = SeededDatabase("directory", "FLAT");
        Assert.True(db.TryGetTable("docs", out var table));
        Assert.NotNull(table.VectorQueryOptimizer);

        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (5, 'late', [1,0.05,0,0])");
        db.ExecuteSQL("UPDATE docs SET embedding = '[0.99,0.14,0,0]' WHERE id = 4");
        db.ExecuteSQL("DELETE FROM docs WHERE id = 2");

        Assert.Equal(2, _activity.RowChanges);
        Assert.Equal(1, _activity.RowRemovals);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void Insert_AfterTheBuild_IsReturnedByTheOptimizedQuery_WithoutAReopen(string mode, string engine)
    {
        var db = SeededDatabase(mode, engine);

        // The index answers: id 1 is the exact match and id 3 the closest of the rest.
        Assert.Equal([1L, 3L], Ids(QueryTop(db, 2)));
        Assert.Equal(1, _activity.OptimizedAnswers);

        // A row written after the build, second nearest of all: only an index that took it in can rank it there — the
        // graph built from the four rows answers [1, 3] for the rest of this session.
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (5, 'late', [1,0.05,0,0])");

        var optimized = QueryTop(db, 2);
        Assert.Equal([1L, 5L], Ids(optimized));
        Assert.Equal(2, _activity.OptimizedAnswers);
        Assert.Equal(ScanIds(db, 2), Ids(optimized));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void Update_OfAnEmbedding_MovesTheRowInTheOptimizedAnswer(string mode, string engine)
    {
        var db = SeededDatabase(mode, engine);

        // Row 4 starts as the farthest row; the update moves it to second place — ahead of row 3, which the graph built
        // from the old vectors still ranks second.
        db.ExecuteSQL("UPDATE docs SET embedding = '[0.99,0.14,0,0]' WHERE id = 4");

        var optimized = QueryTop(db, 2);
        Assert.Equal([1L, 4L], Ids(optimized));
        Assert.Equal(1, _activity.OptimizedAnswers);
        Assert.Equal(ScanIds(db, 2), Ids(optimized));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void Delete_OfARow_RemovesItFromTheOptimizedAnswer(string mode, string engine)
    {
        var db = SeededDatabase(mode, engine);

        db.ExecuteSQL("DELETE FROM docs WHERE id = 1");

        var optimized = QueryTop(db, 1);
        Assert.Equal([3L], Ids(optimized));
        Assert.Equal(1, _activity.OptimizedAnswers);
        Assert.Equal(ScanIds(db, 1), Ids(optimized));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void Delete_ThenInsertOfTheSameKey_AnswersTheNewRow(string mode, string engine)
    {
        var db = SeededDatabase(mode, engine);

        // The key is deleted and comes back with a vector that is nearest of all: the id the map kept for it has to be
        // reused, or the row would be invisible to the index.
        db.ExecuteSQL("DELETE FROM docs WHERE id = 1");
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (1, 'again', [1,0.05,0,0])");

        var optimized = QueryTop(db, 1);
        Assert.Equal([1L], Ids(optimized));
        Assert.Equal(ScanIds(db, 1), Ids(optimized));
    }

    /// <summary>
    /// Creates a database on the given layout with four documents whose distances to <c>[1,0,0,0]</c> are distinct, and
    /// one vector index built over them — the state a write then has to keep in step.
    /// </summary>
    /// <param name="mode">The storage layout (<c>directory</c> or <c>single-file</c>).</param>
    /// <param name="engine">The index engine (<c>FLAT</c>, <c>HNSW</c> or <c>DISKANN</c>).</param>
    /// <returns>The open database, one handle per test case.</returns>
    private IDatabase SeededDatabase(string mode, string engine)
    {
        var path = mode == "single-file"
            ? Path.Combine(_root, $"{engine}.scdb")
            : Path.Combine(_root, engine);

        var db = _provider.GetRequiredService<DatabaseFactory>().Create(path, "pw", config: new DatabaseConfig());
        _db = db;

        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT, embedding VECTOR(4))");
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (1, 'nearest', [1,0,0,0])");
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (2, 'orthogonal', [0,1,0,0])");
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (3, 'close', [0.8,0.6,0,0])");
        db.ExecuteSQL("INSERT INTO docs (id, body, embedding) VALUES (4, 'far', [0,0,1,0])");
        db.ExecuteSQL($"CREATE VECTOR INDEX idx_docs ON docs(embedding) USING {engine}");

        return db;
    }

    /// <summary>Runs the ranked statement and asks for the top <paramref name="k"/> rows.</summary>
    /// <param name="db">The database.</param>
    /// <param name="k">How many rows to ask for.</param>
    /// <returns>The rows the statement answered with, nearest first.</returns>
    private static List<Dictionary<string, object>> QueryTop(IDatabase db, int k) =>
        db.ExecuteQuery($"{Query} LIMIT {k}", new Dictionary<string, object?>());

    /// <summary>
    /// The same statement answered by a full scan: the index is dropped first, so the rows are read and sorted instead of
    /// coming from the graph.
    /// </summary>
    /// <param name="db">The database.</param>
    /// <param name="k">How many rows to ask for.</param>
    /// <returns>The ids the scan ranks first.</returns>
    private static List<long> ScanIds(IDatabase db, int k)
    {
        db.ExecuteSQL("DROP VECTOR INDEX idx_docs ON docs");
        return Ids(QueryTop(db, k));
    }

    /// <summary>Projects the <c>id</c> column of the answered rows.</summary>
    /// <param name="rows">The answered rows.</param>
    /// <returns>The ids, in the order the statement returned them.</returns>
    private static List<long> Ids(List<Dictionary<string, object>> rows) =>
        [.. rows.Select(row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture))];
}

/// <summary>What the live index did during one test run (issue #963).</summary>
internal sealed class VectorWriteActivity
{
    /// <summary>Gets or sets how many queries the live index answered (a <see langword="null"/> answer is the scan).</summary>
    internal int OptimizedAnswers { get; set; }

    /// <summary>Gets or sets how many row changes the optimizer was told about.</summary>
    internal int RowChanges { get; set; }

    /// <summary>Gets or sets how many row removals the optimizer was told about.</summary>
    internal int RowRemovals { get; set; }

    /// <summary>Gets or sets how many indexes this run built.</summary>
    internal int Builds { get; set; }

    /// <summary>Gets or sets how many artifacts this run restored.</summary>
    internal int Loads { get; set; }

    /// <summary>Gets or sets how many non-empty artifacts this run serialised.</summary>
    internal int Serializations { get; set; }
}

/// <summary>
/// Wraps the real optimizer so a test can see whether the <b>live index</b> answered a query and that it heard about
/// every write (issue #963). Every call is delegated, so the graph, the manager and the parser stay the real
/// implementation; the activity record is shared with the scoped instances, because the engine scopes one optimizer per
/// database.
/// </summary>
internal sealed class VectorWriteRecordingOptimizer : IVectorQueryOptimizer
{
    private readonly IVectorQueryOptimizer _inner;
    private readonly VectorWriteActivity _activity;

    /// <summary>Initializes a new recording decorator.</summary>
    /// <param name="inner">The real optimizer.</param>
    /// <param name="activity">The record shared with this test run's scoped instances.</param>
    internal VectorWriteRecordingOptimizer(IVectorQueryOptimizer inner, VectorWriteActivity activity)
    {
        _inner = inner;
        _activity = activity;
    }

    /// <inheritdoc />
    public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
        _inner.CanOptimize(tableName, columnName, distanceFunctionName, limit);

    /// <inheritdoc />
    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt)
    {
        var answer = _inner.ExecuteOptimized(
            table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt);
        if (answer is not null)
        {
            _activity.OptimizedAnswers++;
        }

        return answer;
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>>? ExecuteOptimized(
        ITable table,
        string tableName,
        string vectorColumnName,
        string distanceFunctionName,
        object? queryVector,
        int limit,
        bool noEncrypt,
        VectorKeySetFilter filter)
    {
        var answer = _inner.ExecuteOptimized(
            table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt, filter);
        if (answer is not null)
        {
            _activity.OptimizedAnswers++;
        }

        return answer;
    }

    /// <inheritdoc />
    public string GetExplainPlan(string tableName, string columnName) =>
        _inner.GetExplainPlan(tableName, columnName);

    /// <inheritdoc />
    public string GetExplainPlan(string tableName, string columnName, VectorKeySetFilter? filter) =>
        _inner.GetExplainPlan(tableName, columnName, filter);

    /// <inheritdoc />
    public void BuildIndex(ITable table, string tableName, string columnName, string indexType)
    {
        _activity.Builds++;
        _inner.BuildIndex(table, tableName, columnName, indexType);
    }

    /// <inheritdoc />
    public void BuildIndex(
        ITable table,
        string tableName,
        string columnName,
        string indexType,
        IReadOnlyDictionary<string, string>? parameters)
    {
        _activity.Builds++;
        _inner.BuildIndex(table, tableName, columnName, indexType, parameters);
    }

    /// <inheritdoc />
    public void DropIndex(string tableName, string columnName) =>
        _inner.DropIndex(tableName, columnName);

    /// <inheritdoc />
    public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
        new VectorWriteRecordingOptimizer(_inner.CreateScoped(databaseScope), _activity);

    /// <inheritdoc />
    public byte[]? TrySerializeIndex(string tableName, string columnName)
    {
        var artifact = _inner.TrySerializeIndex(tableName, columnName);
        if (artifact is { Length: > 0 })
        {
            _activity.Serializations++;
        }

        return artifact;
    }

    /// <inheritdoc />
    public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact)
    {
        _activity.Loads++;
        _inner.LoadIndex(table, tableName, columnName, indexType, artifact);
    }

    /// <inheritdoc />
    public VectorIndexIdentity? DescribeEngine(string indexType) => _inner.DescribeEngine(indexType);

    /// <inheritdoc />
    public void OnRowChanged(ITable table, string tableName, object? rowKey, object? vectorOrNull)
    {
        _activity.RowChanges++;
        _inner.OnRowChanged(table, tableName, rowKey, vectorOrNull);
    }

    /// <inheritdoc />
    public void OnRowRemoved(ITable table, string tableName, object? rowKey)
    {
        _activity.RowRemovals++;
        _inner.OnRowRemoved(table, tableName, rowKey);
    }

    /// <inheritdoc />
    public bool IsIndexInStep(ITable table, string tableName, string columnName) =>
        _inner.IsIndexInStep(table, tableName, columnName);
}

