// <copyright file="PgSequenceCatalogTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Server.Core.Catalog;

/// <summary>
/// The PostgreSQL wire catalog answers <c>pg_sequences</c>, <c>pg_sequence</c> and the relkind <c>S</c> rows of
/// <c>pg_class</c> from the engine's sequences (issue #874 follow-up). They were empty, so pgAdmin, DBeaver and DB Deck
/// listed no sequences. Runs on both storage layouts, with a reopen, because the rows come from the persisted registry.
/// </summary>
public sealed class PgSequenceCatalogTests : IDisposable
{
    private const string SequencesQuery =
        "SELECT schemaname, sequencename, sequenceowner, data_type, start_value, min_value, max_value, increment_by, cycle, cache_size, last_value " +
        "FROM pg_sequences ORDER BY schemaname, sequencename";

    private const string JoinQuery =
        """
        SELECT n.nspname, c.relname, c.relkind, s.seqtypid, s.seqstart, s.seqincrement, s.seqmin, s.seqmax, s.seqcache, s.seqcycle
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_sequence s ON s.seqrelid = c.oid
        ORDER BY n.nspname, c.relname
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-pgseq-" + Guid.NewGuid().ToString("N"));
    private readonly PgCatalogService _catalog = new(NullLogger<PgCatalogService>.Instance);
    private readonly ServiceProvider _provider;

    public PgSequenceCatalogTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgSequences_ListsEachSequenceWithItsDefinitionAndLastValue(bool singleFile)
    {
        await using (var db = Open(singleFile))
        {
            CreateSequences(db);
            AssertSequencesView(Query(db, SequencesQuery));
        }

        // The registry is persisted: a reopened database reports the same rows, last_value included.
        await using (var reopened = Open(singleFile))
        {
            AssertSequencesView(Query(reopened, SequencesQuery));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgClassJoin_ReachesNamespaceAndPgSequence(bool singleFile)
    {
        await using var db = Open(singleFile);
        CreateSequences(db);

        var rows = Query(db, JoinQuery).Select(Line).ToList();

        long min = long.MinValue;
        long max = long.MaxValue;
        Assert.Equal(
        [
            $"public|desc_seq|S|20|100|-1|{min}|100|1|False",
            $"public|fresh_seq|S|20|1|1|1|{max}|1|False",
            $"public|order_seq|S|20|10|5|1|{max}|1|False",
            $"sales|seq|S|20|1|1|1|{max}|1|False",
        ], rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgClass_ReportsSequencesAsRelkindS_InTheirSchema(bool singleFile)
    {
        await using var db = Open(singleFile);
        CreateSequences(db);
        db.ExecuteSQL("CREATE TABLE seq_neighbour (id INTEGER PRIMARY KEY)");

        var rows = Query(db, "SELECT relname, relkind, relnatts, relhasindex, relpersistence, relowner FROM pg_class WHERE relkind = 'S' ORDER BY relname")
            .Select(Line).ToList();

        Assert.Equal(
        [
            "desc_seq|S|3|False|p|10",
            "fresh_seq|S|3|False|p|10",
            "order_seq|S|3|False|p|10",
            "seq|S|3|False|p|10",
        ], rows);

        var oids = Query(db, "SELECT oid FROM pg_class").Select(static r => r["oid"]?.ToString()).ToList();
        Assert.Equal(oids.Count, oids.Distinct(StringComparer.Ordinal).Count());

        var schemas = Query(db, "SELECT nspname FROM pg_namespace ORDER BY nspname").Select(Line).ToList();
        Assert.Contains("sales", schemas);
        Assert.Contains("public", schemas);
    }

    [Fact]
    public async Task SequenceInAnUndeclaredSchema_StillHasANamespaceRow()
    {
        await using var db = Open(singleFile: false);
        db.ExecuteSQL("CREATE SEQUENCE audit.trail_seq");

        var rows = Query(
            db,
            "SELECT n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'S'")
            .Select(Line).ToList();

        Assert.Equal(["audit|trail_seq"], rows);
    }

    [Fact]
    public async Task NoSequences_LeavesTheSequenceCatalogsEmpty()
    {
        await using var db = Open(singleFile: false);
        db.ExecuteSQL("CREATE TABLE plain (id INTEGER PRIMARY KEY)");

        Assert.Empty(Query(db, SequencesQuery));
        Assert.Empty(Query(db, "SELECT seqrelid FROM pg_sequence"));
        Assert.Empty(Query(db, "SELECT relname FROM pg_class WHERE relkind = 'S'"));
    }

    public void Dispose()
    {
        _provider.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void CreateSequences(IDatabase db)
    {
        db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");
        db.ExecuteSQL("CREATE SEQUENCE fresh_seq");
        db.ExecuteSQL("CREATE SEQUENCE desc_seq START WITH 100 INCREMENT BY -1");
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE SEQUENCE sales.seq");
        _ = db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq");
        _ = db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq");
        _ = db.ExecuteQuery("SELECT NEXT VALUE FOR desc_seq");
    }

    private static void AssertSequencesView(List<Dictionary<string, object?>> rows)
    {
        long min = long.MinValue;
        long max = long.MaxValue;
        Assert.Equal(
        [
            $"public|desc_seq|admin|bigint|100|{min}|100|-1|False|1|100",
            $"public|fresh_seq|admin|bigint|1|1|{max}|1|False|1|",
            $"public|order_seq|admin|bigint|10|1|{max}|5|False|1|15",
            $"sales|seq|admin|bigint|1|1|{max}|1|False|1|",
        ], rows.Select(Line).ToList());
    }

    private IDatabase Open(bool singleFile)
    {
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        return singleFile
            ? factory.CreateWithOptions(Path.Combine(_root, "seq.scdb"), "pg-seq-test-key", DatabaseOptions.CreateSingleFileDefault())
            : factory.Create(Path.Combine(_root, "seqdir"), "pg-seq-test-key");
    }

    private List<Dictionary<string, object?>> Query(IDatabase db, string sql)
    {
        Assert.True(_catalog.TryHandleCatalogQuery(sql, db, "testdb", "admin", out var rows, out _), "catalog query was not handled");
        return rows;
    }

    private static string Line(Dictionary<string, object?> row) =>
        string.Join("|", row.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture)));
}
