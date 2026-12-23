// <copyright file="PgCatalogResultTypesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Buffers.Binary;
using System.Text;
using SharpCoreDB.Server.Core.Catalog;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// The type each result column of a catalog query is described with: a column reference keeps its catalog column's
/// type through an alias, a qualifier, a derived table or a scalar subquery; an expression whose result type is known
/// gets it; anything else stays text (25). And a catalog value in its column's type: an OID the catalog keeps as text
/// sent as an oid, an int2vector kept as <c>" 1 2 "</c> sent as PostgreSQL writes it.
/// </summary>
public sealed class PgCatalogResultTypesTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS rt_items (id INTEGER PRIMARY KEY, label TEXT NOT NULL)");
        await _fixture.ExecuteSetupSqlAsync("CREATE INDEX IF NOT EXISTS ix_rt_items_label ON rt_items (label)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Theory]
    [InlineData("SELECT oid, relname, relnatts, relhasindex, relkind, reltuples FROM pg_class WHERE relname = 'rt_items'", new[] { 26, 19, 21, 16, 18, 700 })]
    [InlineData("SELECT c.oid AS id, c.relname name FROM pg_catalog.pg_class AS c WHERE c.relname = 'rt_items'", new[] { 26, 19 })]
    [InlineData("SELECT x.n, x.k FROM (SELECT relnatts AS n, relkind AS k FROM pg_class) x WHERE x.k = 'r'", new[] { 21, 18 })]
    [InlineData("SELECT (SELECT count(*) FROM pg_attribute a WHERE a.attrelid = c.oid), c.relname FROM pg_class c WHERE c.relname = 'rt_items'", new[] { 20, 19 })]
    [InlineData("SELECT * FROM pg_namespace WHERE nspname = 'public'", new[] { 26, 19, 26, 25 })]
    [InlineData("SELECT CASE WHEN relkind = 'r' THEN 1 ELSE 0 END, CASE WHEN relkind = 'r' THEN 'table' ELSE NULL END, CASE WHEN relhasindex THEN 1 ELSE 'x' END FROM pg_class WHERE relname = 'rt_items'", new[] { 23, 25, 25 })]
    [InlineData("SELECT relnatts + 1, has_table_privilege(oid, 'SELECT'), coalesce(relnatts, 0), CAST(oid AS bigint), CAST(relname AS varchar) FROM pg_class WHERE relname = 'rt_items'", new[] { 25, 16, 21, 20, 1043 })]
    [InlineData("SELECT DISTINCT i.indisprimary, i.indkey FROM pg_index i JOIN pg_class c ON c.oid = i.indrelid WHERE c.relname = 'rt_items'", new[] { 16, 22 })]
    [InlineData("SELECT ordinal_position, is_nullable, column_name, data_type FROM information_schema.columns WHERE table_name = 'rt_items'", new[] { 23, 1043, 19, 1043 })]
    [InlineData("SELECT conname, contype, conkey FROM pg_constraint WHERE conname = 'no_such_constraint'", new[] { 19, 18, 1005 })]
    public void TryHandleCatalogQuery_ResultColumns_AreDescribedInTheirPostgreSqlTypes(string sql, int[] expected)
    {
        var service = _fixture.GetPgCatalogService();
        var db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;

        Assert.True(service.TryHandleCatalogQuery(sql, db, "testdb", "admin", null, out var result), "catalog query was not handled");

        Assert.Equal(result.Columns.Count, result.ColumnTypes.Count);
        Assert.Equal(expected, result.ColumnTypes);
    }

    /// <summary>
    /// Every value of the typed catalogs, on each storage layout and after a reopen, is of its column's type: it encodes
    /// in binary at the type's size (a bool one byte, an int2 two, an oid four), never falling back to its text.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryHandleCatalogQuery_EveryValue_EncodesInItsColumnsType_OnBothLayouts(bool singleFile)
    {
        var root = Path.Combine(Path.GetTempPath(), "scdb-typed-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var factory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SharpCoreDB.DatabaseFactory>(provider);
        var path = Path.Combine(root, singleFile ? "typed.scdb" : "typed");
        SharpCoreDB.Interfaces.IDatabase Open() => singleFile
            ? factory.CreateWithOptions(path, "pw", SharpCoreDB.DatabaseOptions.CreateSingleFileDefault())
            : factory.Create(path, "pw");
        try
        {
            var database = Open();
            database.ExecuteSQL("CREATE TABLE lt_parent (id INTEGER PRIMARY KEY, name TEXT NOT NULL DEFAULT 'x')");
            database.ExecuteSQL("CREATE TABLE lt_child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES lt_parent(id), note TEXT UNIQUE)");
            database.ExecuteSQL("CREATE INDEX ix_lt_child_parent ON lt_child (parent_id)");
            database.Flush();
            await database.DisposeAsync();

            database = Open();
            try
            {
                var service = _fixture.GetPgCatalogService();
                foreach (var source in new[] { "pg_class", "pg_attribute", "pg_catalog.pg_attrdef", "pg_index", "pg_constraint", "pg_type", "pg_namespace", "pg_roles", "pg_database", "pg_tables", "pg_catalog.pg_depend", "information_schema.columns", "information_schema.key_column_usage" })
                {
                    Assert.True(service.TryHandleCatalogQuery($"SELECT * FROM {source}", database, "typed", "admin", null, out var result), source);
                    Assert.NotEmpty(result.Rows);
                    Assert.Contains(result.ColumnTypes, static t => t != PgCatalogTypes.Text);
                    AssertEncodesInType(source, result.Rows, result.Columns, result.ColumnTypes);
                }
            }
            finally
            {
                await database.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A file still held open by the engine's background flush; the temp folder is cleaned up later.
            }
        }
    }

    private static void AssertEncodesInType(string source, List<Dictionary<string, object?>> rows, List<string> columns, List<int> types)
    {
        foreach (var row in rows)
        {
            for (var i = 0; i < columns.Count; i++)
            {
                var cell = PgCatalogTypes.Encode(row.GetValueOrDefault(columns[i]), types[i], 1);
                if (cell is null)
                {
                    continue;
                }

                int? size = types[i] switch
                {
                    PgCatalogTypes.Bool or PgCatalogTypes.Char => 1,
                    PgCatalogTypes.Int2 => 2,
                    PgCatalogTypes.Int4 or PgCatalogTypes.Oid or PgCatalogTypes.Float4 => 4,
                    PgCatalogTypes.Int8 or PgCatalogTypes.Float8 or PgCatalogTypes.Timestamptz => 8,
                    _ => null,
                };
                if (size is { } expected)
                {
                    Assert.True(cell.Length == expected, $"{source}.{columns[i]} = '{row[columns[i]]}' encoded in {cell.Length} bytes as type {types[i]}");
                }
                else if (types[i] is PgCatalogTypes.Int2Vector or PgCatalogTypes.OidVector or PgCatalogTypes.Int2Array or PgCatalogTypes.OidArray or PgCatalogTypes.TextArray)
                {
                    Assert.True(cell.Length >= 12 && BinaryPrimitives.ReadInt32BigEndian(cell) is 0 or 1, $"{source}.{columns[i]} = '{row[columns[i]]}' is not an array");
                }
            }
        }
    }

    [Fact]
    public void Encode_CatalogValues_AreSentInTheirColumnsTypes()
    {
        Assert.Equal("t", Text(PgCatalogTypes.Encode("t", PgCatalogTypes.Bool, 0)));
        Assert.Equal([1], PgCatalogTypes.Encode("t", PgCatalogTypes.Bool, 1));
        Assert.Equal(2200u, BinaryPrimitives.ReadUInt32BigEndian(PgCatalogTypes.Encode("2200", PgCatalogTypes.Oid, 1)));
        Assert.Equal((short)-1, BinaryPrimitives.ReadInt16BigEndian(PgCatalogTypes.Encode(-1L, PgCatalogTypes.Int2, 1)));
        Assert.Equal("1 2", Text(PgCatalogTypes.Encode(" 1 2 ", PgCatalogTypes.Int2Vector, 0)));
        Assert.Equal("{1,2}", Text(PgCatalogTypes.Encode(" 1 2 ", PgCatalogTypes.Int2Array, 0)));
        Assert.Equal("{}", Text(PgCatalogTypes.Encode("  ", PgCatalogTypes.Int2Array, 0)));
        Assert.Equal(string.Empty, Text(PgCatalogTypes.Encode(string.Empty, PgCatalogTypes.Char, 0)));
        Assert.Equal([0], PgCatalogTypes.Encode(string.Empty, PgCatalogTypes.Char, 1));
        Assert.Null(PgCatalogTypes.Encode(null, PgCatalogTypes.Int4, 1));

        // int2vector " 1 2 " in binary: one dimension, no nulls, int2 elements, two of them from lower bound 0.
        var vector = PgCatalogTypes.Encode(" 1 2 ", PgCatalogTypes.Int2Vector, 1)!;
        Assert.Equal([1, 0, 21, 2, 0], Enumerable.Range(0, 5).Select(i => BinaryPrimitives.ReadInt32BigEndian(vector.AsSpan(i * 4))));
        Assert.Equal(2, BinaryPrimitives.ReadInt32BigEndian(vector.AsSpan(20)));
        Assert.Equal((short)1, BinaryPrimitives.ReadInt16BigEndian(vector.AsSpan(24)));

        // A value that is not of its column's type is sent as its text, never thrown.
        Assert.Equal("abc", Text(PgCatalogTypes.Encode("abc", PgCatalogTypes.Int4, 1)));
    }

    private static string Text(byte[]? cell) => Encoding.UTF8.GetString(cell!);
}
