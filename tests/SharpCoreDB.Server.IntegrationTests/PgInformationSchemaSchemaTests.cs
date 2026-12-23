// <copyright file="PgInformationSchemaSchemaTests.cs" company="MPCoreDeveloper">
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
/// The PostgreSQL wire's <c>information_schema</c> views report each object in its own schema, as PostgreSQL and the
/// pg_catalog tables do: <c>sales.orders</c> is <c>table_schema = 'sales'</c>, <c>table_name = 'orders'</c>. The wire
/// built <c>columns</c> and <c>schemata</c> itself and put every column in <c>public</c> under the table's whole
/// registered name, and listed only the three built-in schemas. Runs on both storage layouts, with a reopen.
/// </summary>
public sealed class PgInformationSchemaSchemaTests : IDisposable
{
    private const string DatabaseName = "wiredb";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-pgis-" + Guid.NewGuid().ToString("N"));
    private readonly PgCatalogService _catalog = new(NullLogger<PgCatalogService>.Instance);
    private readonly ServiceProvider _provider;

    public PgInformationSchemaSchemaTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Columns_SchemaQualifiedTable_ReportsItsSchemaAndLocalName_AfterReopenToo(bool singleFile)
    {
        await using (var db = Open(singleFile))
        {
            Create(db);
            AssertColumnsPlacement(db);
        }

        await using (var reopened = Open(singleFile))
        {
            AssertColumnsPlacement(reopened);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Columns_FilteredBySchemaOrByLocalName_FindTheSchemaQualifiedTable(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        Assert.Equal(
            ["big_orders|id", "big_orders|amount", "orders|id", "orders|customer_id", "orders|amount"],
            Lines(Query(db, "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'sales' ORDER BY table_name, ordinal_position")));
        Assert.Equal(
            ["sales|id", "sales|customer_id", "sales|amount"],
            Lines(Query(db, "SELECT table_schema, column_name FROM information_schema.columns WHERE table_name = 'orders' ORDER BY ordinal_position")));
        Assert.Empty(Query(db, "SELECT column_name FROM information_schema.columns WHERE table_name = 'sales.orders'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schemata_ListsTheBuiltInCreatedAndImpliedSchemas_AfterReopenToo(bool singleFile)
    {
        await using (var db = Open(singleFile))
        {
            Create(db);
            AssertSchemata(db);
        }

        await using (var reopened = Open(singleFile))
        {
            AssertSchemata(reopened);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InformationSchemaViews_ReportTheSessionDatabaseAsTheCatalog(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        foreach (var sql in new[]
        {
            "SELECT DISTINCT table_catalog FROM information_schema.tables",
            "SELECT DISTINCT table_catalog FROM information_schema.columns",
            "SELECT DISTINCT udt_catalog FROM information_schema.columns",
            "SELECT DISTINCT catalog_name FROM information_schema.schemata",
            "SELECT DISTINCT constraint_catalog FROM information_schema.table_constraints",
        })
        {
            Assert.Equal([DatabaseName], Lines(Query(db, sql)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherViews_PlaceTheSchemaQualifiedObjectsInTheirSchema(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        Assert.Equal(
            ["public|customers|BASE TABLE", "public|tags|BASE TABLE", "sales|big_orders|VIEW", "sales|orders|BASE TABLE"],
            Lines(Query(db, "SELECT table_schema, table_name, table_type FROM information_schema.tables ORDER BY table_schema, table_name")));
        Assert.Equal(["sales|big_orders"], Lines(Query(db, "SELECT table_schema, table_name FROM information_schema.views")));
        Assert.Equal(
            ["sales|orders|customer_id", "sales|orders|id"],
            Lines(Query(db, "SELECT table_schema, table_name, column_name FROM information_schema.key_column_usage WHERE table_schema = 'sales' ORDER BY column_name")));
        Assert.Equal(
            ["sales|orders|FOREIGN KEY", "sales|orders|PRIMARY KEY"],
            Lines(Query(db, "SELECT table_schema, table_name, constraint_type FROM information_schema.table_constraints WHERE table_name = 'orders' ORDER BY constraint_type")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Columns_AgreeWithPgAttribute_OnTypesPositionsAndTheHiddenRowId(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        // tags has no primary key: its internal _rowid key is not a column of either catalog, and the positions agree.
        Assert.Equal(
            ["label|2|text|NOCASE", "weight|3|double precision|", "hits|4|bigint|"],
            Lines(Query(db, "SELECT column_name, ordinal_position, data_type, collation_name FROM information_schema.columns WHERE table_name = 'tags' ORDER BY ordinal_position")));
        Assert.Equal(
            ["label|2|text", "weight|3|double precision", "hits|4|bigint"],
            Lines(Query(db,
                """
                SELECT a.attname, a.attnum, format_type(a.atttypid, a.atttypmod)
                FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
                WHERE c.relname = 'tags' AND a.attnum > 0
                ORDER BY a.attnum
                """)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Columns_ViewOverASchemaQualifiedTable_ReportsTheBaseColumnTypes(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        Assert.Equal(
            ["id|integer", "amount|integer"],
            Lines(Query(db, "SELECT column_name, data_type FROM information_schema.columns WHERE table_schema = 'sales' AND table_name = 'big_orders' ORDER BY ordinal_position")));
    }

    public void Dispose()
    {
        _provider.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void Create(IDatabase db)
    {
        db.ExecuteSQL("CREATE SCHEMA archive");
        db.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES public.customers (id), amount INTEGER)");
        db.ExecuteSQL("CREATE VIEW sales.big_orders AS SELECT id, amount FROM sales.orders WHERE amount > 100");
        db.ExecuteSQL("CREATE TABLE tags (label TEXT COLLATE NOCASE, weight REAL, hits LONG)");
    }

    private void AssertColumnsPlacement(IDatabase db)
    {
        var lines = Lines(Query(db, "SELECT table_schema, table_name, column_name FROM information_schema.columns ORDER BY table_schema, table_name, ordinal_position"));
        Assert.Contains("public|customers|id", lines);
        Assert.Contains("sales|orders|id", lines);
        Assert.Contains("sales|orders|customer_id", lines);
        Assert.Contains("sales|big_orders|amount", lines);
        Assert.DoesNotContain(lines, static l => l.Contains("sales.", StringComparison.Ordinal));
    }

    private void AssertSchemata(IDatabase db)
    {
        var schemas = Lines(Query(db, "SELECT schema_name FROM information_schema.schemata"));
        Assert.Equal(["public", "pg_catalog", "information_schema", "archive", "sales"], schemas);
        Assert.Equal(
            Lines(Query(db, "SELECT nspname FROM pg_namespace")),
            schemas);
        Assert.Equal(["sales"], Lines(Query(db, "SELECT schema_name FROM information_schema.schemata WHERE schema_name = 'sales'")));
    }

    private IDatabase Open(bool singleFile)
    {
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        return singleFile
            ? factory.CreateWithOptions(Path.Combine(_root, "is.scdb"), "pg-is-test-key", DatabaseOptions.CreateSingleFileDefault())
            : factory.Create(Path.Combine(_root, "isdir"), "pg-is-test-key");
    }

    private List<Dictionary<string, object?>> Query(IDatabase db, string sql)
    {
        Assert.True(_catalog.TryHandleCatalogQuery(sql, db, DatabaseName, "admin", out var rows, out _), "catalog query was not handled");
        return rows;
    }

    private static List<string> Lines(List<Dictionary<string, object?>> rows) =>
        [.. rows.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture))))];
}
