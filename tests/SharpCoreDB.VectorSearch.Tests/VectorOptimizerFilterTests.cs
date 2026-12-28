// <copyright file="VectorOptimizerFilterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// The SQL admission of issue #965: a filtered vector query uses the index <em>only</em> when its predicate reduces to
/// a key set (<c>col = literal</c> or <c>col IN (…)</c> over a hash-indexed column), and every other predicate still
/// scans. The route is observed with a recording optimizer installed through
/// <see cref="IDatabase.SetVectorQueryOptimizer"/>, so "was the index used" is answered by the call that was made and
/// not inferred from the rows that came back — with the answers themselves compared against the scan.
/// </summary>
public sealed class VectorOptimizerFilterTests : IDisposable
{
    private const string QueryVectorLiteral = "'[1,0,0,0]'";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_VectorFilter_{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private readonly VectorIndexManager _manager = new(new VectorSearchOptions());
    private readonly RecordingOptimizer _spy;
    private IDatabase? _db;

    /// <summary>Registers vector support exactly as a host application would, plus the recording optimizer.</summary>
    public VectorOptimizerFilterTests()
    {
        _provider = new ServiceCollection()
            .AddSharpCoreDB()
            .AddVectorSupport()
            .BuildServiceProvider();
        _spy = new RecordingOptimizer(new VectorQueryOptimizer(_manager));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        (_db as IDisposable)?.Dispose();
        _provider.Dispose();
        _manager.Dispose();

        try
        {
            if (Directory.Exists(_path))
                Directory.Delete(_path, true);
        }
        catch (IOException)
        {
            // A leaked temp directory must not fail the suite.
        }
    }

    [Fact]
    public void FilteredEqualityQuery_UsesTheIndex_AndReturnsOnlyTheMatchingRows()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, body, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 2 ORDER BY distance LIMIT 3");

        // Collection 2 holds ids 3 and 4 — fewer than the 3 asked for, and exactly those.
        Assert.Equal(new[] { 3L, 4L }, Ids(rows));
        Assert.Equal(1, _spy.FilteredCalls);
        Assert.Equal(0, _spy.UnfilteredCalls);
        Assert.Equal("collection_id", _spy.FilterColumn);
        Assert.Equal(2, _spy.FilterKeyCount);
    }

    [Fact]
    public void FilteredInQuery_UsesTheIndex_AndReturnsOnlyTheMatchingRows()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id IN (1, 3) ORDER BY distance LIMIT 3");

        // Collections 1 and 3 hold ids 1, 2, 5, 6; the three nearest are 1, 2, 5.
        Assert.Equal(new[] { 1L, 2L, 5L }, Ids(rows));
        Assert.Equal(1, _spy.FilteredCalls);
        Assert.Equal(4, _spy.FilterKeyCount);
    }

    [Fact]
    public void FilteredQuery_MatchesTheScanAnswer()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        const string sql =
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id IN (2, 4) ORDER BY distance LIMIT 3";

        _spy.Reset();
        var fromIndex = Query(db, sql);
        Assert.Equal(1, _spy.FilteredCalls);

        db.SetVectorQueryOptimizer(null);
        var fromScan = Query(db, sql);

        Assert.Equal(Ids(fromScan), Ids(fromIndex));
    }

    [Fact]
    public void FilteredQuery_WithNoMatchingRows_ReturnsNoRows()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 99 ORDER BY distance LIMIT 3");

        // The predicate matches nothing, so the filtered answer is empty — never the unfiltered top-k.
        Assert.Empty(rows);
        Assert.Equal(1, _spy.FilteredCalls);
        Assert.Equal(0, _spy.FilterKeyCount);
    }

    [Fact]
    public void FilteredQuery_WithARangePredicate_Scans()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id > 2 ORDER BY distance LIMIT 3");

        // Collections 3 and 4 (ids 5..8) match; the scan answers with the three nearest, and the index route was never
        // asked — a range is not an id set.
        Assert.Equal(new[] { 5L, 6L, 7L }, Ids(rows));
        Assert.Equal(0, _spy.FilteredCalls);
        Assert.Equal(0, _spy.UnfilteredCalls);
    }


    [Fact]
    public void FilteredQuery_WithACompoundPredicate_Scans()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 2 AND id > 3 ORDER BY distance LIMIT 3");

        Assert.Equal(new[] { 4L }, Ids(rows));
        Assert.Equal(0, _spy.FilteredCalls);
        Assert.Equal(0, _spy.UnfilteredCalls);
    }

    [Fact]
    public void FilteredQuery_WithALiteralThatIsNotTheColumnsType_Scans()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 2.0 ORDER BY distance LIMIT 3");

        // A REAL literal against an INTEGER column: the hash lookup and SQL's numeric coercion need not agree, so the
        // admission declines and the scan answers.
        Assert.Equal(0, _spy.FilteredCalls);
    }

    [Fact]
    public void FilteredDescendingQuery_Scans()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 2 ORDER BY distance DESC LIMIT 2");

        // DESC asks for the farthest, which a nearest-first graph cannot answer; the scan still does.
        Assert.Equal(2, rows.Count);
        Assert.Equal(0, _spy.FilteredCalls);
    }

    [Fact]
    public void FilteredQuery_WithAHashIndexedTextColumn_UsesTheIndex()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE INDEX idx_body ON docs(body)");
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE body = 'c3' ORDER BY distance LIMIT 2");

        Assert.Equal(new[] { 3L }, Ids(rows));
        Assert.Equal(1, _spy.FilteredCalls);
        Assert.Equal("body", _spy.FilterColumn);
    }

    [Fact]
    public void FilteredQuery_WithAnHnswIndex_TakesTheScanPath()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING HNSW");
        const string sql =
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs WHERE collection_id = 2 ORDER BY distance LIMIT 3";

        _spy.Reset();
        var optimized = Query(db, sql);

        // The SQL admits the key set, and the index refuses it (issue #965) — so the optimizer declines and the scan
        // answers, with the same rows.
        Assert.Equal(1, _spy.FilteredCalls);
        db.SetVectorQueryOptimizer(null);
        Assert.Equal(Ids(Query(db, sql)), Ids(optimized));
    }

    [Fact]
    public void UnfilteredQuery_IsUnchanged()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        _spy.Reset();

        var rows = Query(
            db,
            $"SELECT id, vec_distance_cosine(embedding, {QueryVectorLiteral}) AS distance " +
            "FROM docs ORDER BY distance LIMIT 2");

        Assert.Equal(new[] { 1L, 2L }, Ids(rows));
        Assert.Equal(1, _spy.UnfilteredCalls);
        Assert.Equal(0, _spy.FilteredCalls);
    }

    [Fact]
    public void ExplainPlan_ForAFilteredDiskAnnQuery_NamesTheFilterAndTheBeam()
    {
        IDatabase db = SeededDatabase();
        db.ExecuteSQL("CREATE VECTOR INDEX idx_docs ON docs(embedding) USING DISKANN");
        var optimizer = new VectorQueryOptimizer(_manager);

        string plan = optimizer.GetExplainPlan(
            "docs",
            "embedding",
            new VectorKeySetFilter("collection_id", [1L, 2L]));

        Assert.Contains("filter=collection_id key-set(2 keys)", plan);
        Assert.Contains("beam=max(k, ", plan);
        Assert.Contains("x2 to 64*k", plan);
    }


    /// <summary>
    /// Creates the database through the DI factory with eight documents whose cosine distance to <c>[1,0,0,0]</c>
    /// grows with the id, so an answer can be read as a list of ids, and a hash index on <c>collection_id</c> — the
    /// column the filtered queries reduce to a key set.
    /// </summary>
    /// <returns>The open database; the recording optimizer is installed on it.</returns>
    private IDatabase SeededDatabase()
    {
        if (_db is not null)
        {
            return _db;
        }

        var factory = _provider.GetRequiredService<DatabaseFactory>();
        var db = factory.Create(_path, "pw", isReadOnly: false, config: new DatabaseConfig());

        db.ExecuteSQL(
            "CREATE TABLE docs (id INTEGER PRIMARY KEY, collection_id INTEGER, body TEXT, embedding VECTOR(4))");

        // Collections run 1,1,2,2,3,3,4,4 over ids 1..8; the second component grows with the id, so the cosine
        // distance to [1,0,0,0] is strictly increasing in the id.
        for (int id = 1; id <= 8; id++)
        {
            int collection = ((id - 1) / 2) + 1;
            string second = (0.1f * (id - 1)).ToString("0.0", CultureInfo.InvariantCulture);
            db.ExecuteSQL(
                $"INSERT INTO docs (id, collection_id, body, embedding) " +
                $"VALUES ({id}, {collection}, 'c{id}', [1,{second},0,0])");
        }

        db.ExecuteSQL("CREATE INDEX idx_col ON docs(collection_id)");
        db.SetVectorQueryOptimizer(_spy);

        _db = db;
        return db;
    }

    private static List<Dictionary<string, object>> Query(IDatabase db, string sql)
        => db.ExecuteQuery(sql, new Dictionary<string, object?>());

    private static long[] Ids(List<Dictionary<string, object>> rows) =>
        [.. rows.Select(row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture))];


    /// <summary>
    /// Delegates every optimizer call to the real one and records which route a query took (issue #965): whether the
    /// filtered overload was asked for, and with which key set. That is the observation the SQL admission tests
    /// need — the rows alone cannot say whether the index answered them.
    /// </summary>
    /// <param name="inner">The optimizer that actually answers.</param>
    private sealed class RecordingOptimizer(IVectorQueryOptimizer inner) : IVectorQueryOptimizer
    {
        /// <summary>Gets how many times the unfiltered execute was called.</summary>
        public int UnfilteredCalls { get; private set; }

        /// <summary>Gets how many times the filtered execute was called.</summary>
        public int FilteredCalls { get; private set; }

        /// <summary>Gets the column of the last key-set filter.</summary>
        public string? FilterColumn { get; private set; }

        /// <summary>Gets how many row keys the last key-set filter carried.</summary>
        public int? FilterKeyCount { get; private set; }

        /// <summary>Forgets the calls recorded so far.</summary>
        public void Reset()
        {
            UnfilteredCalls = 0;
            FilteredCalls = 0;
            FilterColumn = null;
            FilterKeyCount = null;
        }

        /// <inheritdoc />
        public bool CanOptimize(string tableName, string columnName, string distanceFunctionName, int limit) =>
            inner.CanOptimize(tableName, columnName, distanceFunctionName, limit);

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
            UnfilteredCalls++;
            return inner.ExecuteOptimized(
                table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt);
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
            FilteredCalls++;
            FilterColumn = filter.ColumnName;
            FilterKeyCount = filter.RowKeys.Count;
            return inner.ExecuteOptimized(
                table, tableName, vectorColumnName, distanceFunctionName, queryVector, limit, noEncrypt, filter);
        }

        /// <inheritdoc />
        public string GetExplainPlan(string tableName, string columnName) =>
            inner.GetExplainPlan(tableName, columnName);

        /// <inheritdoc />
        public string GetExplainPlan(string tableName, string columnName, VectorKeySetFilter? filter) =>
            inner.GetExplainPlan(tableName, columnName, filter);

        /// <inheritdoc />
        public void BuildIndex(ITable table, string tableName, string columnName, string indexType) =>
            inner.BuildIndex(table, tableName, columnName, indexType);

        /// <inheritdoc />
        public void BuildIndex(
            ITable table,
            string tableName,
            string columnName,
            string indexType,
            IReadOnlyDictionary<string, string>? parameters) =>
            inner.BuildIndex(table, tableName, columnName, indexType, parameters);

        /// <inheritdoc />
        public void DropIndex(string tableName, string columnName) => inner.DropIndex(tableName, columnName);

        /// <inheritdoc />
        public IVectorQueryOptimizer CreateScoped(string databaseScope) =>
            new RecordingOptimizer(inner.CreateScoped(databaseScope));

        /// <inheritdoc />
        public byte[]? TrySerializeIndex(string tableName, string columnName) =>
            inner.TrySerializeIndex(tableName, columnName);

        /// <inheritdoc />
        public VectorIndexIdentity? DescribeEngine(string indexType) => inner.DescribeEngine(indexType);

        /// <inheritdoc />
        public void LoadIndex(ITable table, string tableName, string columnName, string indexType, byte[] artifact) =>
            inner.LoadIndex(table, tableName, columnName, indexType, artifact);
    }
}

