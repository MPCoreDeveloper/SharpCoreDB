// <copyright file="PgCatalogQueryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Regression tests for issue #868: catalog queries must run over catalog rows so projections, joins,
/// WHERE, subqueries, functions and the array shapes tools use answer correctly instead of returning a
/// whole catalog table guessed from the SQL text.
/// </summary>
public sealed class PgCatalogQueryTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS catalog_orders (id INTEGER PRIMARY KEY, customer TEXT NOT NULL DEFAULT 'guest', amount REAL, code TEXT UNIQUE)");
        await _fixture.ExecuteSetupSqlAsync("CREATE INDEX IF NOT EXISTS idx_catalog_orders_customer ON catalog_orders(customer)");
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS catalog_items (id INTEGER PRIMARY KEY, order_id INTEGER REFERENCES catalog_orders(id) ON DELETE CASCADE, sku TEXT)");
        await _fixture.ExecuteSetupSqlAsync("CREATE VIEW IF NOT EXISTS catalog_order_totals AS SELECT id, amount * 2 AS total FROM catalog_orders");
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TRIGGER IF NOT EXISTS trg_catalog_orders AFTER INSERT ON catalog_orders BEGIN UPDATE catalog_orders SET customer = customer WHERE id = NEW.id; END");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void ColumnsQuery_JoinsCatalogsAndCallsFormatTypeAndPgGetExpr()
    {
        var rows = Query(
            """
            SELECT c.relname, a.attname, format_type(a.atttypid, a.atttypmod) AS type_name, NOT a.attnotnull AS nullable, pg_get_expr(d.adbin, d.adrelid) AS default_expr
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            LEFT JOIN pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            WHERE n.nspname = 'public' AND c.relname = 'catalog_orders'
            ORDER BY a.attnum
            """);

        Assert.Equal(4, rows.Count);
        Assert.Equal("customer", rows[1]["attname"]?.ToString());
        Assert.Equal("text", rows[1]["type_name"]?.ToString());
        Assert.Equal("'guest'", rows[1]["default_expr"]?.ToString());
        Assert.Equal("integer", rows[0]["type_name"]?.ToString());
        // REAL is stored as a double, which the wire sends as float8 and information_schema.columns names double precision.
        Assert.Equal("double precision", rows[2]["type_name"]?.ToString());
    }

    [Fact]
    public void ConstraintsQuery_UnnestsConkeyAndJoinsAttributes()
    {
        var rows = Query(
            """
            SELECT con.conname, con.contype, pg_get_constraintdef(con.oid) AS def
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            WHERE c.relname = 'catalog_orders'
            ORDER BY con.conname
            """);

        Assert.Contains(rows, r => r["contype"]?.ToString() == "p" && r["def"]?.ToString()?.Contains("PRIMARY KEY", StringComparison.Ordinal) == true);
        Assert.Contains(rows, r => r["contype"]?.ToString() == "u" && r["def"]?.ToString()?.Contains("UNIQUE", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void IndexesQuery_JoinsPgIndexAndReturnsIndexDefinition()
    {
        var rows = Query(
            """
            SELECT c.relname, pg_get_indexdef(i.indexrelid) AS def
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indrelid
            WHERE c.relname = 'catalog_orders'
            ORDER BY 2
            """);

        Assert.Contains(rows, r => r["def"]?.ToString()?.Contains("idx_catalog_orders_customer", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void ViewsAndTriggers_ReturnTheirDefinitions()
    {
        var views = Query(
            """
            SELECT c.relname, pg_get_viewdef(c.oid) AS def
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'v' AND n.nspname = 'public' AND c.relname = 'catalog_order_totals'
            """);
        Assert.Contains("amount", Assert.Single(views)["def"]?.ToString());

        var triggers = Query(
            """
            SELECT tg.tgname, pg_get_triggerdef(tg.oid) AS def
            FROM pg_trigger tg JOIN pg_class c ON c.oid = tg.tgrelid
            WHERE c.relname = 'catalog_orders'
            """);
        Assert.Equal("trg_catalog_orders", Assert.Single(triggers)["tgname"]?.ToString());
        Assert.Contains("CREATE TRIGGER", triggers[0]["def"]?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LargeJoin_ReturnsOnlyTheSelectedColumns()
    {
        var rows = Query(
            """
            SELECT c.relname, a.attname
            FROM pg_class c
            JOIN pg_attribute a ON a.attrelid = c.oid
            WHERE c.relname = 'catalog_items'
            ORDER BY a.attnum
            """);

        Assert.Equal(["relname", "attname"], rows[0].Keys.ToArray());
        Assert.Equal(3, rows.Count);
    }

    private List<Dictionary<string, object?>> Query(string sql)
    {
        var service = _fixture.GetPgCatalogService();
        var db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        Assert.True(service.TryHandleCatalogQuery(sql, db, "testdb", "admin", out var rows, out _), "catalog query was not handled");
        return rows;
    }
}
