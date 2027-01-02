// <copyright file="NpgsqlDeckSchemaObjectsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Globalization;
using Npgsql;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// What a PostgreSQL database tool reads and writes for the objects of a schema, through Npgsql, on both storage
/// layouts. The reads are DB Deck's (Passenger's database tool) as it sends them: its Show DDL reads of a table's
/// columns and constraints, its schema comparison's key and routine reads, its object tree's routines, the rows of a
/// view in a schema, a hex bytea literal it writes for a blob, and the <c>RETURNING *</c> of an insert into a quoted
/// schema-qualified table. Before this an identity or computed column read as a plain one (so a tool wrote values
/// into it), a table CHECK read <c>CHECK (CHECK (…))</c>, a procedure in a schema was listed in <c>public</c> as
/// <c>sales.p</c>, a foreign key of a composite-key table on directory storage had no columns, a view in a schema
/// could not be read, <c>'\x0102ff'::bytea</c> stored the byte <c>0x30</c>, and the RETURNING row arrived after a
/// NoData Npgsql refused.
/// </summary>
public sealed class NpgsqlDeckSchemaObjectsTests
{
    private const string Directory = "Directory";
    private const string SingleFile = "SingleFile";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task ObjectTree_PartitionsRead_ListsNoPartitions(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE orders (id INTEGER PRIMARY KEY, total DECIMAL)");

        var partitions = await RowsAsync(connection,
            "SELECT n.nspname, c.relname, CAST(c.relkind AS text), pn.nspname, p.relname, pg_get_expr(c.relpartbound, c.oid) FROM pg_class c "
            + "JOIN pg_namespace n ON n.oid=c.relnamespace LEFT JOIN pg_inherits i ON i.inhrelid=c.oid LEFT JOIN pg_class p ON p.oid=i.inhparent "
            + "AND p.relkind='p' LEFT JOIN pg_namespace pn ON pn.oid=p.relnamespace WHERE c.relkind='p' OR p.oid IS NOT NULL");
        var inherits = await RowsAsync(connection, "SELECT inhrelid, inhparent, inhseqno, inhdetachpending FROM pg_catalog.pg_inherits");

        Assert.Empty(partitions);
        Assert.Empty(inherits);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Completion_ColumnsOfSixtyTables_GiveEachColumnItsType(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        for (int i = 10; i < 70; i++)
        {
            await ExecuteAsync(connection, $"CREATE TABLE t{i} (id INTEGER PRIMARY KEY, {(i % 2 == 0 ? "a TEXT" : "a BIGINT")}, c DECIMAL)");
        }

        // The type is looked up for each column, over three catalog tables: 60 tables took longer than the tool waits.
        var rows = await RowsAsync(connection,
            "SELECT table_schema, table_name, column_name, (SELECT format_type(a.atttypid, a.atttypmod) FROM pg_catalog.pg_attribute a "
            + "JOIN pg_catalog.pg_class c ON c.oid=a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=table_schema "
            + "AND c.relname=table_name AND a.attname=column_name) FROM information_schema.columns "
            + "WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1, 2, ordinal_position");

        Assert.Equal(Enumerable.Range(10, 60).SelectMany(static i => new[]
        {
            $"public|t{i}|id|integer", $"public|t{i}|a|{(i % 2 == 0 ? "text" : "bigint")}", $"public|t{i}|c|numeric",
        }), rows);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task ShowDdl_TableThatIsNoPartition_ReadsNoParentAndItsIndexes(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER)");
        await ExecuteAsync(connection, "CREATE INDEX ix_orders_customer ON orders(customer_id)");

        var partitioning = await RowsAsync(connection,
            "SELECT quote_ident(pn.nspname) || '.' || quote_ident(p.relname), pg_get_expr(c.relpartbound, c.oid), "
            + "CASE WHEN c.relkind='p' THEN pg_get_partkeydef(c.oid) END FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace "
            + "LEFT JOIN pg_inherits i ON i.inhrelid=c.oid AND c.relispartition LEFT JOIN pg_class p ON p.oid=i.inhparent "
            + "LEFT JOIN pg_namespace pn ON pn.oid=p.relnamespace WHERE n.nspname=@schema AND c.relname=@name",
            ("schema", "public"), ("name", "orders"));
        var indexes = await RowsAsync(connection,
            "SELECT pg_get_indexdef(i.indexrelid) FROM pg_index i JOIN pg_class c ON c.oid=i.indrelid JOIN pg_namespace n ON n.oid=c.relnamespace "
            + "WHERE n.nspname=@schema AND c.relname=@name AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid=i.indexrelid) "
            + "AND NOT EXISTS (SELECT 1 FROM pg_inherits ii WHERE ii.inhrelid=i.indexrelid) ORDER BY 1",
            ("schema", "public"), ("name", "orders"));

        Assert.Equal(["NULL|NULL|NULL"], partitioning);
        Assert.Equal("CREATE INDEX ix_orders_customer ON public.orders", Assert.Single(indexes)[..48]);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task QuoteIdent_PlainMixedCaseAndReservedNames_QuotesAsPostgreSqlDoes(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE names (plain_1 INTEGER PRIMARY KEY, \"MixedCase\" TEXT, \"two words\" TEXT, \"order\" TEXT, \"1st\" TEXT)");

        var rows = await RowsAsync(connection,
            "SELECT quote_ident(a.attname), pg_catalog.quote_ident(c.relname) FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid "
            + "WHERE c.relname=@name AND a.attnum>0 ORDER BY a.attnum", ("name", "names"));

        Assert.Equal(["plain_1|names", "\"MixedCase\"|names", "\"two words\"|names", "\"order\"|names", "\"1st\"|names"], rows);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task ShowDdlColumns_IdentityAndComputedColumns_ReportTheirKindAndExpression(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection,
            "CREATE TABLE gadgets (id INTEGER GENERATED BY DEFAULT AS IDENTITY (START WITH 100 INCREMENT BY 5) PRIMARY KEY, "
            + "code INTEGER GENERATED ALWAYS AS IDENTITY, qty INTEGER, price DECIMAL, total DECIMAL GENERATED ALWAYS AS (qty * price) STORED, "
            + "doubled INTEGER AS (qty * 2) VIRTUAL, note TEXT DEFAULT 'none')");

        var ddl = await RowsAsync(connection,
            "SELECT a.attname, pg_get_expr(d.adbin, d.adrelid), a.attidentity::text, a.attgenerated::text FROM pg_attribute a "
            + "JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid "
            + "AND d.adnum=a.attnum WHERE n.nspname=@schema AND c.relname=@name AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum",
            ("schema", "public"), ("name", "gadgets"));
        var columns = await RowsAsync(connection,
            "SELECT column_name, is_identity, identity_generation, is_generated, generation_expression, "
            + "CASE WHEN is_identity='YES' OR is_generated='ALWAYS' THEN 1 ELSE 0 END FROM information_schema.columns "
            + "WHERE table_schema=@schema AND table_name=@table ORDER BY ordinal_position",
            ("schema", "public"), ("table", "gadgets"));

        Assert.Equal(
        [
            "id|NULL|d|", "code|NULL|a|", "qty|NULL||", "price|NULL||", "total|qty * price||s", "doubled|qty * 2||v", "note|'none'||",
        ], ddl);
        Assert.Equal(
        [
            "id|YES|BY DEFAULT|NEVER|NULL|1", "code|YES|ALWAYS|NEVER|NULL|1", "qty|NO|NULL|NEVER|NULL|0", "price|NO|NULL|NEVER|NULL|0",
            "total|NO|NULL|ALWAYS|qty * price|1", "doubled|NO|NULL|ALWAYS|qty * 2|1", "note|NO|NULL|NEVER|NULL|0",
        ], columns);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task ShowDdlConstraints_TableCheck_IsWrittenOnce(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE accounts (id INTEGER PRIMARY KEY, credit DECIMAL, lo INTEGER CHECK (lo > 0), CHECK (credit >= 0))");

        var rows = await RowsAsync(connection,
            "SELECT pg_get_constraintdef(k.oid, true) FROM pg_constraint k JOIN pg_class c ON c.oid=k.conrelid JOIN pg_namespace n "
            + "ON n.oid=c.relnamespace WHERE n.nspname=@schema AND c.relname=@name AND k.contype::text='c' ORDER BY 1",
            ("schema", "public"), ("name", "accounts"));

        Assert.Equal(["CHECK (credit >= 0)", "CHECK (lo > 0)"], rows);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Routines_ProcedureInASchema_IsListedInThatSchemaUnderItsBareName(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE SCHEMA sales");
        await ExecuteAsync(connection, "CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, note TEXT)");
        await ExecuteAsync(connection, "CREATE PROCEDURE sales.reset_notes BEGIN UPDATE sales.orders SET note = 'none' END");
        await ExecuteAsync(connection, "CREATE PROCEDURE bump @id INTEGER BEGIN UPDATE sales.orders SET note = note WHERE id = @id END");

        var tree = await RowsAsync(connection,
            "SELECT routine_schema, routine_name, routine_type FROM information_schema.routines "
            + "WHERE routine_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1,2");
        var sales = await RowsAsync(connection,
            "SELECT p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')', pg_get_functiondef(p.oid) FROM pg_proc p "
            + "JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema AND p.prokind IN ('f','p') ORDER BY 1",
            ("schema", "sales"));
        var publicRoutines = await RowsAsync(connection,
            "SELECT p.proname FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema ORDER BY 1",
            ("schema", "public"));

        Assert.Equal(["public|bump|PROCEDURE", "sales|reset_notes|PROCEDURE"], tree);
        // Issue #901: pg_get_functiondef prints PostgreSQL's shape, not the engine's CREATE PROCEDURE … AS BEGIN … END.
        Assert.Equal(
            ["reset_notes()|CREATE OR REPLACE PROCEDURE \"sales\".\"reset_notes\"() LANGUAGE sql AS $procedure$ UPDATE sales.orders SET note = 'none' $procedure$"],
            sales);
        Assert.Equal(["bump"], publicRoutines);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task CallRunsAProcedure_AndAMaterializedViewsColumnsKeepTheirTypes(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE mv_base (id INTEGER, name TEXT, amount DECIMAL)");
        await ExecuteAsync(connection, "INSERT INTO mv_base VALUES (1, 'one', 105), (2, 'two', 205)");
        await ExecuteAsync(connection, "CREATE MATERIALIZED VIEW mv_totals AS SELECT id, name, amount FROM mv_base WHERE id > 0");
        await ExecuteAsync(connection, "CREATE PROCEDURE rename_base @name TEXT BEGIN UPDATE mv_base SET name = 'x' END");

        // Issue #901 (1): CALL is PostgreSQL's spelling for invoking a procedure over the wire; the positional
        // argument maps onto the declared parameter.
        await ExecuteAsync(connection, "CALL rename_base('gone')");
        Assert.Equal(["1|x", "2|x"], await RowsAsync(connection, "SELECT id, name FROM mv_base ORDER BY id"));

        // Issue #901 (3): a materialized view's columns keep the types of the columns they project.
        var mv = await RowsAsync(connection,
            "SELECT a.attname, format_type(a.atttypid, a.atttypmod) FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relname = 'mv_totals' ORDER BY a.attnum");
        var baseTable = await RowsAsync(connection,
            "SELECT a.attname, format_type(a.atttypid, a.atttypmod) FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid WHERE c.relname = 'mv_base' ORDER BY a.attnum");
        Assert.NotEmpty(mv);
        Assert.Equal(baseTable, mv);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task CompareKeys_ForeignKeyOfACompositeKeyTable_NamesItsColumn(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE SCHEMA sales");
        await ExecuteAsync(connection, "CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER)");
        await ExecuteAsync(connection,
            "CREATE TABLE sales.order_lines (order_id INTEGER, line_no INTEGER, sku TEXT, CONSTRAINT pk_lines PRIMARY KEY (order_id, line_no), "
            + "CONSTRAINT fk_lines_order FOREIGN KEY (order_id) REFERENCES sales.orders(id))");

        var rows = await RowsAsync(connection,
            "SELECT c.relname, con.conname, CAST(con.contype AS text), array_to_string(ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY "
            + "k(n, o) JOIN pg_attribute a ON a.attrelid=con.conrelid AND a.attnum=k.n ORDER BY k.o), ','), r.relname, array_to_string(ARRAY("
            + "SELECT a.attname FROM unnest(con.confkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid=con.confrelid AND a.attnum=k.n "
            + "ORDER BY k.o), ','), rn.nspname FROM pg_constraint con JOIN pg_class c ON c.oid=con.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace "
            + "LEFT JOIN pg_class r ON r.oid=con.confrelid LEFT JOIN pg_namespace rn ON rn.oid=r.relnamespace WHERE n.nspname=@schema "
            + "AND con.contype IN ('f') ORDER BY 1, 2",
            ("schema", "sales"));

        Assert.Equal(["order_lines|fk_lines_order|f|order_id|orders|id|sales"], rows);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task ShowDdlKeys_CompositePrimaryKey_IsThePrimaryKeyAndItsIndexOverBothColumns(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE SCHEMA sales");
        await ExecuteAsync(connection,
            "CREATE TABLE sales.order_lines (order_id INTEGER, line_no INTEGER, sku TEXT, CONSTRAINT pk_lines PRIMARY KEY (order_id, line_no))");
        await ExecuteAsync(connection, "CREATE TABLE cells (x INTEGER, y INTEGER, v TEXT, PRIMARY KEY (x, y))");

        var keys = await RowsAsync(connection,
            "SELECT tc.constraint_type, kcu.column_name, tc.constraint_name FROM information_schema.table_constraints tc "
            + "JOIN information_schema.key_column_usage kcu ON tc.constraint_name=kcu.constraint_name AND tc.table_schema=kcu.table_schema AND tc.table_name=kcu.table_name "
            + "WHERE tc.table_schema=@schema AND tc.table_name=@table ORDER BY tc.constraint_name,kcu.ordinal_position",
            ("schema", "sales"), ("table", "order_lines"));
        var nullable = await RowsAsync(connection,
            "SELECT c.column_name, c.is_nullable, a.attnotnull FROM information_schema.columns c JOIN pg_attribute a ON a.attname=c.column_name "
            + "JOIN pg_class t ON t.oid=a.attrelid AND t.relname=c.table_name WHERE c.table_schema=@schema AND c.table_name=@table ORDER BY c.ordinal_position",
            ("schema", "sales"), ("table", "order_lines"));
        var constraints = await RowsAsync(connection,
            "SELECT c.relname, con.conname, CAST(con.contype AS text), array_to_string(ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY "
            + "k(n, o) JOIN pg_attribute a ON a.attrelid=con.conrelid AND a.attnum=k.n ORDER BY k.o), ','), pg_get_constraintdef(con.oid), i.relname "
            + "FROM pg_constraint con JOIN pg_class c ON c.oid=con.conrelid LEFT JOIN pg_class i ON i.oid=con.conindid "
            + "WHERE con.contype IN ('p','u') ORDER BY 1");
        var indexes = await RowsAsync(connection,
            "SELECT t.relname, i.relname, ix.indisprimary, ix.indisunique, array_to_string(ARRAY(SELECT a.attname FROM unnest(ix.indkey) WITH ORDINALITY k(n, o) "
            + "JOIN pg_attribute a ON a.attrelid=t.oid AND a.attnum=k.n ORDER BY k.o), ','), pg_get_indexdef(ix.indexrelid) "
            + "FROM pg_index ix JOIN pg_class i ON i.oid=ix.indexrelid JOIN pg_class t ON t.oid=ix.indrelid ORDER BY 1, 2");
        var listed = await RowsAsync(connection, "SELECT schemaname, tablename, indexname FROM pg_indexes ORDER BY 1, 2, 3");

        Assert.Equal(["PRIMARY KEY|order_id|pk_lines", "PRIMARY KEY|line_no|pk_lines"], keys);
        Assert.Equal(["order_id|NO|True", "line_no|NO|True", "sku|YES|False"], nullable);
        Assert.Equal(
        [
            "cells|PRIMARY_KEY:cells|p|x,y|PRIMARY KEY (\"x\", \"y\")|cells_pkey",
            "order_lines|pk_lines|p|order_id,line_no|PRIMARY KEY (\"order_id\", \"line_no\")|pk_lines",
        ], constraints);
        Assert.Equal(
        [
            "cells|cells_pkey|True|True|x,y|CREATE UNIQUE INDEX cells_pkey ON public.cells USING btree (x, y)",
            "order_lines|pk_lines|True|True|order_id,line_no|CREATE UNIQUE INDEX pk_lines ON sales.order_lines USING btree (order_id, line_no)",
        ], indexes);
        Assert.Equal(["public|cells|cells_pkey", "sales|order_lines|pk_lines"], listed);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Rows_ViewInASchema_AreReadByItsQuotedQualifiedName(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE SCHEMA sales");
        await ExecuteAsync(connection, "CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER)");
        await ExecuteAsync(connection, "INSERT INTO sales.orders VALUES (1, 12), (2, 3)");
        await ExecuteAsync(connection, "CREATE VIEW sales.big_orders AS SELECT id, qty FROM sales.orders WHERE qty > 10");

        Assert.Equal(["1|12"], await RowsAsync(connection, "SELECT * FROM \"sales\".\"big_orders\" ORDER BY 1 LIMIT 501"));
        Assert.Equal(["1|12"], await RowsAsync(connection, "SELECT * FROM sales.big_orders WHERE qty > @p0", ("p0", 5)));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task Update_HexByteaLiteral_StoresTheBytes(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE photos (id INTEGER PRIMARY KEY, data BLOB)");
        await ExecuteAsync(connection, "INSERT INTO photos (id) VALUES (1)");
        await ExecuteAsync(connection, "UPDATE \"public\".\"photos\" SET \"data\" = '\\x0102ff'::bytea WHERE \"id\" = 1");
        await ExecuteAsync(connection, "INSERT INTO photos VALUES (2, '\\xCAFE'::bytea)");

        await using var command = new NpgsqlCommand("SELECT data FROM photos ORDER BY id", connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var values = new List<byte[]>();
        while (await reader.ReadAsync(Token))
        {
            values.Add((byte[])reader.GetValue(0));
        }

        Assert.Equal([new byte[] { 0x01, 0x02, 0xff }, new byte[] { 0xca, 0xfe }], values);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public async Task InsertReturningStar_QuotedQualifiedTable_DescribesAndReadsTheRow(string mode)
    {
        await using var server = await DeckServer.StartAsync(mode);
        await using var connection = await server.OpenAsync();
        await ExecuteAsync(connection, "CREATE TABLE \"Mixed Case\".\"Odd Items\" (\"Item Key\" TEXT PRIMARY KEY, label TEXT)");

        var rows = await RowsAsync(connection,
            "INSERT INTO \"Mixed Case\".\"Odd Items\" (\"Item Key\", \"label\") VALUES (@p0, @p1) RETURNING *", ("p0", "B"), ("p1", "Banana"));

        Assert.Equal(["B|Banana"], rows);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<List<string>> RowsAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await using var reader = await command.ExecuteReaderAsync(Token);
        var rows = new List<string>();
        while (await reader.ReadAsync(Token))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(string.Join("|", values.Select(static v => v is DBNull ? "NULL" : Convert.ToString(v, CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    /// <summary>The in-process server over one storage layout, with the loopback listener Npgsql connects to.</summary>
    private sealed class DeckServer : IAsyncDisposable
    {
        private readonly TestServerFixture _fixture;
        private readonly NpgsqlLoopbackServer _server;

        private DeckServer(TestServerFixture fixture)
        {
            _fixture = fixture;
            _server = new NpgsqlLoopbackServer(fixture);
        }

        public static async Task<DeckServer> StartAsync(string storageMode)
        {
            var fixture = new TestServerFixture { StorageMode = storageMode };
            await fixture.InitializeAsync();
            return new DeckServer(fixture);
        }

        public async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(_server.ConnectionString);
            await connection.OpenAsync(Token);
            return connection;
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            await _fixture.DisposeAsync();
        }
    }
}
