// <copyright file="PgSchemaPlacementTests.cs" company="MPCoreDeveloper">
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
/// The PostgreSQL wire catalog lists a schema-qualified table, view and index in its schema (issue #874 follow-up):
/// <c>sales.orders</c> is <c>orders</c> in the <c>sales</c> namespace, as PostgreSQL lists it. Every one was listed in
/// <c>public</c> under its whole registered name, so a tool showed a <c>public."sales.orders"</c> that does not exist.
/// Runs on both storage layouts, with a reopen.
/// </summary>
public sealed class PgSchemaPlacementTests : IDisposable
{
    private const string ClassQuery =
        """
        SELECT n.nspname, c.relname, c.relkind
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'v', 'i')
        ORDER BY n.nspname, c.relname
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-pgschema-" + Guid.NewGuid().ToString("N"));
    private readonly PgCatalogService _catalog = new(NullLogger<PgCatalogService>.Instance);
    private readonly ServiceProvider _provider;

    public PgSchemaPlacementTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgClass_ListsEachRelationInItsSchemaUnderItsLocalName(bool singleFile)
    {
        await using (var db = Open(singleFile))
        {
            Create(db);
            AssertPlacement(db);
        }

        await using (var reopened = Open(singleFile))
        {
            AssertPlacement(reopened);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgTablesViewsAndIndexes_ReportTheSchemaAndTheLocalName(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        Assert.Equal(
            ["public|customers", "sales|orders"],
            Lines(Query(db, "SELECT schemaname, tablename FROM pg_tables ORDER BY schemaname, tablename")));
        Assert.Equal(
            ["sales|big_orders"],
            Lines(Query(db, "SELECT schemaname, viewname FROM pg_views ORDER BY viewname")));
        var index = Assert.Single(Query(db, "SELECT schemaname, tablename, indexname, indexdef FROM pg_indexes WHERE indexname = 'idx_orders_amount'"));
        Assert.Equal("sales", index["schemaname"]);
        Assert.Equal("orders", index["tablename"]);
        Assert.Contains("ON sales.orders USING btree (amount)", Convert.ToString(index["indexdef"], CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgConstraint_IsInItsTablesSchema_AndAReferenceIsQuotedPartByPart(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        var row = Assert.Single(Query(db,
            """
            SELECT n.nspname, pg_get_constraintdef(c.oid) AS def
            FROM pg_constraint c
            JOIN pg_namespace n ON n.oid = c.connamespace
            WHERE c.contype = 'f'
            """));
        Assert.Equal("sales", row["nspname"]);
        Assert.Contains("REFERENCES \"public\".\"customers\"", Convert.ToString(row["def"], CultureInfo.InvariantCulture), StringComparison.Ordinal);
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
        db.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES public.customers (id), amount INTEGER)");
        db.ExecuteSQL("CREATE INDEX idx_orders_amount ON sales.orders (amount)");
        db.ExecuteSQL("CREATE VIEW sales.big_orders AS SELECT id, amount FROM sales.orders WHERE amount > 100");
    }

    private void AssertPlacement(IDatabase db)
    {
        var lines = Lines(Query(db, ClassQuery));
        Assert.Contains("public|customers|r", lines);
        Assert.Contains("sales|orders|r", lines);
        Assert.Contains("sales|big_orders|v", lines);
        Assert.Contains("sales|idx_orders_amount|i", lines);
        Assert.DoesNotContain(lines, static l => l.Contains("sales.", StringComparison.Ordinal));
    }

    private IDatabase Open(bool singleFile)
    {
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        return singleFile
            ? factory.CreateWithOptions(Path.Combine(_root, "schema.scdb"), "pg-schema-test-key", DatabaseOptions.CreateSingleFileDefault())
            : factory.Create(Path.Combine(_root, "schemadir"), "pg-schema-test-key");
    }

    private List<Dictionary<string, object?>> Query(IDatabase db, string sql)
    {
        Assert.True(_catalog.TryHandleCatalogQuery(sql, db, "testdb", "admin", out var rows, out _), "catalog query was not handled");
        return rows;
    }

    private static List<string> Lines(List<Dictionary<string, object?>> rows) =>
        [.. rows.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture))))];
}
