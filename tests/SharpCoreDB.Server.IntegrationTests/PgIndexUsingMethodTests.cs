// <copyright file="PgIndexUsingMethodTests.cs" company="MPCoreDeveloper">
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
/// <c>CREATE INDEX ... ON t USING btree (col)</c> is accepted on both storage layouts, and the PostgreSQL wire reports
/// each index under its real access method: <c>pg_get_indexdef</c> and <c>pg_indexes.indexdef</c> read
/// <c>CREATE [UNIQUE] INDEX name ON schema.table USING {btree|hash} (cols)</c>, and <c>pg_class.relam</c> names the
/// method a <c>pg_am</c> row knows. A client that compares indexes builds its CREATE INDEX from the part after
/// <c>USING</c>, so a hash index is reported honestly instead of as btree.
/// </summary>
public sealed class PgIndexUsingMethodTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scdb-pgusing-" + Guid.NewGuid().ToString("N"));
    private readonly PgCatalogService _catalog = new(NullLogger<PgCatalogService>.Instance);
    private readonly ServiceProvider _provider;

    public PgIndexUsingMethodTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgGetIndexDef_UsingBtreeAndColumns_ForSingleMultiUniqueAndSchemaIndexes(bool singleFile)
    {
        await using (var db = Open(singleFile))
        {
            Create(db);
            AssertDefinitions(db);
        }

        await using (var reopened = Open(singleFile))
        {
            AssertDefinitions(reopened);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndexUsingBtree_BeforeAndAfterTheColumnList_CreatesTheIndex(bool singleFile)
    {
        await using var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        db.ExecuteSQL("CREATE INDEX ix_before ON t USING btree (a)");
        db.ExecuteSQL("CREATE INDEX ix_hash ON t USING HASH (b)");
        db.ExecuteSQL("CREATE INDEX ix_plain ON t (a, b)");

        var names = Query(db, "SELECT indexname FROM pg_indexes WHERE tablename = 't' ORDER BY indexname")
            .Select(static r => Convert.ToString(r["indexname"], CultureInfo.InvariantCulture)).ToList();
        Assert.Contains("ix_before", names);
        Assert.Contains("ix_hash", names);
        Assert.Contains("ix_plain", names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndexUsingUnknownMethod_NamesTheMethod_AndCreatesNothing(bool singleFile)
    {
        await using var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)");

        var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE INDEX ix_g ON t USING gist (a)"));
        Assert.Contains("gist", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Query(db, "SELECT indexname FROM pg_indexes WHERE indexname = 'ix_g'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PgClassIndexRow_RelamIsBtree_AndJoinsPgAm(bool singleFile)
    {
        await using var db = Open(singleFile);
        Create(db);

        var rows = Query(db, "SELECT c.relname, a.amname FROM pg_class c JOIN pg_am a ON a.oid = c.relam WHERE c.relkind = 'i' ORDER BY c.relname");
        Assert.NotEmpty(rows);
        Assert.All(rows, static r => Assert.Equal("btree", r["amname"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HashIndexes_AreHonestlyReportedAsHash_RelamJoinsPgAmHash(bool singleFile)
    {
        await using var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        db.ExecuteSQL("CREATE INDEX ix_hash ON t USING HASH (b)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_h ON t USING HASH (a)");
        // A statement without USING keeps the engine's default kind, hash, and is reported honestly as hash too.
        db.ExecuteSQL("CREATE INDEX ix_plain ON t (b)");

        var def = Query(db, "SELECT pg_get_indexdef(i.indexrelid) AS def FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname = 'ix_hash'");
        Assert.Equal("CREATE INDEX ix_hash ON public.t USING hash (b)", Assert.Single(def)["def"]);

        var uniqueDef = Query(db, "SELECT pg_get_indexdef(i.indexrelid) AS def FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname = 'ux_h'");
        Assert.Equal("CREATE UNIQUE INDEX ux_h ON public.t USING hash (a)", Assert.Single(uniqueDef)["def"]);

        var plainDef = Query(db, "SELECT pg_get_indexdef(i.indexrelid) AS def FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname = 'ix_plain'");
        Assert.Equal("CREATE INDEX ix_plain ON public.t USING hash (b)", Assert.Single(plainDef)["def"]);

        var view = Query(db, "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_hash'");
        Assert.Equal("CREATE INDEX ix_hash ON public.t USING hash (b)", Assert.Single(view)["indexdef"]);

        var methods = Query(db, "SELECT c.relname, a.amname FROM pg_class c JOIN pg_am a ON a.oid = c.relam WHERE c.relname IN ('ix_hash', 'ux_h', 'ix_plain') ORDER BY c.relname");
        Assert.Equal(3, methods.Count);
        Assert.All(methods, static r => Assert.Equal("hash", r["amname"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SqliteStyleCreateIndex_WithoutUsing_StillWorks(bool singleFile)
    {
        await using var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)");
        db.ExecuteSQL("CREATE UNIQUE INDEX IF NOT EXISTS ix_s ON t (a)");

        Assert.Single(Query(db, "SELECT indexname FROM pg_indexes WHERE indexname = 'ix_s'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsingAfterTheColumnList_ReadsThroughCreateIndexMethod(bool singleFile)
    {
        await using var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER)");

        db.ExecuteSQL("CREATE INDEX ix_b ON t (a) USING btree");
        db.ExecuteSQL("CREATE INDEX ix_h ON t (a) USING HASH");

        var defs = Query(db,
            "SELECT c.relname, pg_get_indexdef(i.indexrelid) AS def FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE c.relname IN ('ix_b', 'ix_h') ORDER BY c.relname")
            .ToDictionary(
                static r => Convert.ToString(r["relname"], CultureInfo.InvariantCulture)!,
                static r => Convert.ToString(r["def"], CultureInfo.InvariantCulture)!);
        Assert.Equal("CREATE INDEX ix_b ON public.t USING btree (a)", defs["ix_b"]);
        Assert.Equal("CREATE INDEX ix_h ON public.t USING hash (a)", defs["ix_h"]);

        // Issue #900: the after-list spelling reads through CreateIndexMethod like the before-list one, so an
        // unsupported method is refused with its name instead of silently falling back to the default kind.
        var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE INDEX ix_g ON t (a) USING gist"));
        Assert.Contains("gist", ex.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Query(db, "SELECT indexname FROM pg_indexes WHERE indexname = 'ix_g'"));
    }

    private void AssertDefinitions(IDatabase db)
    {
        var rows = Query(db,
            "SELECT c.relname, pg_get_indexdef(i.indexrelid) AS def FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid WHERE NOT i.indisprimary ORDER BY c.relname");
        var defs = rows.ToDictionary(
            static r => Convert.ToString(r["relname"], CultureInfo.InvariantCulture)!,
            static r => Convert.ToString(r["def"], CultureInfo.InvariantCulture)!);
        Assert.Equal("CREATE INDEX ix_single ON public.t USING btree (a)", defs["ix_single"]);
        Assert.Equal("CREATE INDEX ix_multi ON public.t USING btree (a, b)", defs["ix_multi"]);
        Assert.Equal("CREATE UNIQUE INDEX ux_b ON public.t USING btree (b)", defs["ux_b"]);
        Assert.Equal("CREATE INDEX ix_sales ON sales.orders USING btree (amount)", defs["ix_sales"]);
        Assert.Equal("CREATE INDEX \"Ix Mixed\" ON public.t USING btree (a)", defs["Ix Mixed"]);

        var view = Query(db, "SELECT indexname, indexdef FROM pg_indexes WHERE indexname = 'ix_sales'");
        Assert.Equal("CREATE INDEX ix_sales ON sales.orders USING btree (amount)", Assert.Single(view)["indexdef"]);
    }

    private static void Create(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER)");
        db.ExecuteSQL("CREATE INDEX ix_single ON t USING btree (a)");
        db.ExecuteSQL("CREATE INDEX ix_multi ON t USING btree (a, b)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_b ON t USING btree (b)");
        db.ExecuteSQL("CREATE INDEX ix_sales ON sales.orders USING btree (amount)");
        db.ExecuteSQL("CREATE INDEX \"Ix Mixed\" ON t USING btree (a)");
    }

    private IDatabase Open(bool singleFile)
    {
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        return singleFile
            ? factory.CreateWithOptions(Path.Combine(_root, "using.scdb"), "pg-using-test-key", DatabaseOptions.CreateSingleFileDefault())
            : factory.Create(Path.Combine(_root, "usingdir"), "pg-using-test-key");
    }

    private List<Dictionary<string, object?>> Query(IDatabase db, string sql)
    {
        Assert.True(_catalog.TryHandleCatalogQuery(sql, db, "testdb", "admin", out var rows, out _), "catalog query was not handled");
        return rows;
    }

    public void Dispose()
    {
        _provider.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
