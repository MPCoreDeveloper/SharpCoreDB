// <copyright file="NpgsqlCatalogToolTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The schema reads a PostgreSQL database tool sends, through Npgsql, copied verbatim from DB Deck (Passenger's
/// database tool): its object tree, a table's columns, keys, indexes and triggers, the DDL it shows, and the reads its
/// schema comparison makes. They use <c>::</c> casts, <c>CAST</c> over catalog rows, parameterised
/// information_schema queries, information_schema joined to pg_catalog, and the correlated
/// <c>ARRAY(SELECT … unnest(…) WITH ORDINALITY …)</c> shape pgAdmin and DBeaver use too. Before this, the keys and
/// indexes failed, the DDL reads were refused, a parameterised information_schema read dropped the connection or
/// ignored its WHERE, and no index was listed.
/// </summary>
public sealed class NpgsqlCatalogToolTests : IAsyncLifetime
{
    // REAL is stored as a double and sent as float8, so pg_attribute and information_schema.columns name it double precision.
    private const string ColumnType = "(SELECT format_type(a.atttypid, a.atttypmod) FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid=a.attrelid "
        + "JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=table_schema AND c.relname=table_name AND a.attname=column_name)";

    private readonly TestServerFixture _fixture = new();
    private NpgsqlLoopbackServer? _server;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _server = new NpgsqlLoopbackServer(_fixture);
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, credit REAL DEFAULT 0)");
        await ExecuteAsync(connection, "CREATE TABLE IF NOT EXISTS orders (id INTEGER PRIMARY KEY, customer_id INTEGER REFERENCES customers(id), total REAL)");
        await ExecuteAsync(connection, "CREATE INDEX IF NOT EXISTS ix_orders_customer ON orders (customer_id)");
        await ExecuteAsync(connection, "CREATE VIEW IF NOT EXISTS big_orders AS SELECT * FROM orders WHERE total > 100");
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task TableColumns_ParameterisedInformationSchema_ReadsOnlyThatTable_InTheSelectedColumns()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            $"SELECT column_name, {ColumnType}, is_nullable, CASE WHEN is_identity='YES' OR is_generated='ALWAYS' THEN 1 ELSE 0 END "
            + "FROM information_schema.columns WHERE table_schema=@schema AND table_name=@table ORDER BY ordinal_position",
            ("schema", "public"), ("table", "orders"));

        Assert.Equal(["id|integer|NO|0", "customer_id|integer|YES|0", "total|double precision|YES|0"], rows);
    }

    [Fact]
    public async Task Completion_InformationSchemaColumns_JoinedToPgCatalog_TypesEveryColumn()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            $"SELECT table_schema, table_name, column_name, {ColumnType} FROM information_schema.columns "
            + "WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1, 2, ordinal_position");

        Assert.Contains("public|customers|credit|double precision", rows);
        Assert.Contains("public|orders|customer_id|integer", rows);
    }

    [Fact]
    public async Task TableKeys_ParameterisedConstraintViews_JoinWithoutDroppingTheConnection()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT tc.constraint_type, kcu.column_name, tc.constraint_name FROM information_schema.table_constraints tc "
            + "JOIN information_schema.key_column_usage kcu ON tc.constraint_name=kcu.constraint_name AND tc.table_schema=kcu.table_schema AND tc.table_name=kcu.table_name "
            + "WHERE tc.table_schema=@schema AND tc.table_name=@table ORDER BY tc.constraint_name,kcu.ordinal_position",
            ("schema", "public"), ("table", "orders"));

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, static r => r.StartsWith("FOREIGN KEY|customer_id|", StringComparison.Ordinal));
        Assert.Contains(rows, static r => r.StartsWith("PRIMARY KEY|id|", StringComparison.Ordinal));
        Assert.Equal(["1"], await RowsAsync(connection, "SELECT 1"));
    }

    [Fact]
    public async Task TableTriggers_StringAggDistinctOverInformationSchema_Runs()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT trigger_name, string_agg(DISTINCT lower(action_timing || ' ' || event_manipulation), ', ') FROM information_schema.triggers "
            + "WHERE event_object_schema=@schema AND event_object_table=@table GROUP BY trigger_name ORDER BY 1",
            ("schema", "public"), ("table", "orders"));

        Assert.Empty(rows);
    }

    [Fact]
    public async Task TableIndexes_PgIndexes_ListsTheDeclaredIndex()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT indexname, indexdef FROM pg_indexes WHERE schemaname=@schema AND tablename=@table ORDER BY indexname",
            ("schema", "public"), ("table", "orders"));

        Assert.Contains("ix_orders_customer|CREATE INDEX ix_orders_customer ON public.orders USING btree (customer_id)", rows);
    }

    [Fact]
    public async Task Tree_InformationSchemaTables_ListsTablesAndViews()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1,2");

        Assert.Contains("public|big_orders|VIEW", rows);
        Assert.Contains("public|orders|BASE TABLE", rows);
    }

    [Fact]
    public async Task DdlColumns_DoubleColonCasts_ReadTheColumns()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid), a.attidentity::text, a.attgenerated::text "
            + "FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum "
            + "WHERE n.nspname=@schema AND c.relname=@name AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum",
            ("schema", "public"), ("name", "customers"));

        Assert.Equal(3, rows.Count);
        Assert.StartsWith("id|integer|True|", rows[0], StringComparison.Ordinal);
        Assert.StartsWith("name|text|True|", rows[1], StringComparison.Ordinal);
        Assert.StartsWith("credit|double precision|False|0|", rows[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DdlConstraints_DoubleColonCastsInWhereAndOrderBy_ReadTheKeys()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT k.conname, pg_get_constraintdef(k.oid, true) FROM pg_constraint k JOIN pg_class c ON c.oid=k.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace "
            + "WHERE n.nspname=@schema AND c.relname=@name AND k.contype::text<>'n' ORDER BY k.contype::text<>'p', k.conname",
            ("schema", "public"), ("name", "orders"));

        Assert.Equal(2, rows.Count);
        Assert.EndsWith("|PRIMARY KEY (\"id\")", rows[0], StringComparison.Ordinal);
        Assert.Contains("FOREIGN KEY (\"customer_id\") REFERENCES \"customers\" (\"id\")", rows[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DdlView_DoubleColonCast_ReadsTheDefinition()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT c.relkind::text, pg_get_viewdef(c.oid, true) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=@schema AND c.relname=@view",
            ("schema", "public"), ("view", "big_orders"));

        Assert.Equal(["v|SELECT * FROM orders WHERE total > 100"], rows);
    }

    [Fact]
    public async Task CompareKeys_CorrelatedUnnestWithOrdinality_NamesEachKeysColumns()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT c.relname, con.conname, CAST(con.contype AS text), "
            + "array_to_string(ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid=con.conrelid AND a.attnum=k.n ORDER BY k.o), ','), "
            + "r.relname, array_to_string(ARRAY(SELECT a.attname FROM unnest(con.confkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid=con.confrelid AND a.attnum=k.n ORDER BY k.o), ',') "
            + ", rn.nspname FROM pg_constraint con JOIN pg_class c ON c.oid=con.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace LEFT JOIN pg_class r ON r.oid=con.confrelid "
            + "LEFT JOIN pg_namespace rn ON rn.oid=r.relnamespace WHERE n.nspname=@schema AND con.contype IN ('p','f') ORDER BY 1, 2",
            ("schema", "public"));

        Assert.Contains(rows, static r => r.StartsWith("orders|", StringComparison.Ordinal) && r.EndsWith("|f|customer_id|customers|id|public", StringComparison.Ordinal));
        Assert.Contains(rows, static r => r.StartsWith("orders|", StringComparison.Ordinal) && r.EndsWith("|p|id|||", StringComparison.Ordinal));
        Assert.Contains(rows, static r => r.StartsWith("customers|", StringComparison.Ordinal) && r.EndsWith("|p|id|||", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompareIndexes_CorrelatedUnnestWithOrdinality_NamesTheIndexedColumns()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT t.relname, i.relname, ix.indisunique, array_to_string(ARRAY(SELECT a.attname FROM unnest(ix.indkey) WITH ORDINALITY k(n, o) "
            + "JOIN pg_attribute a ON a.attrelid=t.oid AND a.attnum=k.n ORDER BY k.o), ','), substring(pg_get_indexdef(ix.indexrelid) from ' (USING .*)$') "
            + "FROM pg_index ix JOIN pg_class i ON i.oid=ix.indexrelid "
            + "JOIN pg_class t ON t.oid=ix.indrelid JOIN pg_namespace n ON n.oid=t.relnamespace "
            + "WHERE n.nspname=@schema AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid=ix.indexrelid) ORDER BY 1, 2",
            ("schema", "public"));

        Assert.Contains(rows, static r => r.StartsWith("orders|ix_orders_customer|False|customer_id|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompareSequences_CastOverCatalogRows_Runs()
    {
        await using var connection = await OpenAsync();

        var rows = await RowsAsync(connection,
            "SELECT s.sequencename, CAST(s.data_type AS text), CAST(s.start_value AS text), CAST(s.increment_by AS text), "
            + "CAST(s.min_value AS text), CAST(s.max_value AS text), s.cycle FROM pg_sequences s WHERE s.schemaname=@schema AND NOT EXISTS (SELECT 1 FROM pg_class c "
            + "JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_depend d ON d.objid=c.oid WHERE n.nspname=s.schemaname AND c.relname=s.sequencename "
            + "AND d.deptype IN ('a','i')) ORDER BY 1",
            ("schema", "public"));

        Assert.Empty(rows);
    }

    [Fact]
    public async Task DoubleColonCasts_OnUserTables_AndParameters()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, "DELETE FROM customers");
        await ExecuteAsync(connection, "INSERT INTO customers (id, name) VALUES (1, 'Ann')");

        Assert.Equal(["1x"], await RowsAsync(connection, "SELECT id::text || 'x' FROM customers"));
        Assert.Equal(["Ann"], await RowsAsync(connection, "SELECT name FROM customers WHERE id = @id::int4", ("id", "1")));
        Assert.Equal(["orders|3"], await RowsAsync(connection, "SELECT 'orders'::regclass, 1::int4 + 2"));
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_server!.ConnectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        _ = await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>
    /// Each row's values joined by <c>|</c>, as invariant text, a NULL as nothing. The catalog sends each column in its
    /// PostgreSQL type, so a boolean (<c>attnotnull</c>, <c>indisunique</c>) arrives as a bool and reads <c>True</c> or
    /// <c>False</c>; it used to arrive as the text <c>t</c> or <c>f</c>.
    /// </summary>
    private static async Task<List<string>> RowsAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(Token);
        List<string> rows = [];
        while (await reader.ReadAsync(Token))
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}
