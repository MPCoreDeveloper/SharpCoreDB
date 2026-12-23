// <copyright file="SchemaMetadataTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #874: schema-qualified tables report one schema everywhere. <c>information_schema.tables</c> split
/// <c>sales.orders</c> into <c>sales</c> + <c>orders</c>, but <c>columns</c> and the constraint, index, view and
/// trigger views reported <c>public</c> + <c>sales.orders</c>, <c>TableInfo</c> had no schema, and a schema only a
/// table name implied (<c>CREATE TABLE newschema.t2</c>) was missing from <c>information_schema.schemata</c>.
/// </summary>
public sealed class SchemaMetadataTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_SchemaMetadata_{Guid.NewGuid():N}");

    public SchemaMetadataTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<bool> Layouts => new() { false, true };

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private string PathFor(bool singleFile) => Path.Combine(_root, singleFile ? "db.scdb" : "db");

    private IDatabase Open(bool singleFile) => _factory.Create(PathFor(singleFile), "pw");

    private static void Setup(IDatabase db)
    {
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER, code TEXT UNIQUE)");
        db.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TABLE newschema.t2 (id INTEGER)");
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static row => string.Join("|", row.Values.Select(static v => v?.ToString() ?? "NULL")))];

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Columns_SplitSchemaAndTableName(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);

            Assert.Equal(
                ["sales|orders|id", "sales|orders|amount", "sales|orders|code"],
                Rows(db, "SELECT table_schema, table_name, column_name FROM information_schema.columns " +
                    "WHERE table_schema = 'sales' AND table_name = 'orders' ORDER BY ordinal_position"));
            Assert.Equal(
                ["public|customers|id", "public|customers|name"],
                Rows(db, "SELECT table_schema, table_name, column_name FROM information_schema.columns " +
                    "WHERE table_name = 'customers' ORDER BY ordinal_position"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ConstraintAndIndexViews_SplitSchemaAndTableName(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);

            var constraints = Rows(db, "SELECT constraint_schema, table_schema, table_name, constraint_type " +
                "FROM information_schema.table_constraints WHERE table_name = 'orders' ORDER BY constraint_type");
            Assert.Equal(["sales|sales|orders|PRIMARY KEY", "sales|sales|orders|UNIQUE"], constraints);

            var keyColumns = Rows(db, "SELECT table_schema, table_name, column_name " +
                "FROM information_schema.key_column_usage WHERE table_name = 'orders' ORDER BY column_name");
            Assert.Equal(["sales|orders|code", "sales|orders|id"], keyColumns);

            var usage = Rows(db, "SELECT table_schema, table_name " +
                "FROM information_schema.constraint_column_usage WHERE table_schema = 'sales'");
            Assert.Equal(["sales|orders"], usage.Distinct());

            var indexes = Rows(db, "SELECT table_schema, table_name FROM information_schema.indexes " +
                "WHERE table_name = 'orders'");
            Assert.NotEmpty(indexes);
            Assert.Equal(["sales|orders"], indexes.Distinct());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void TableInfo_ReportsSchemaAndLocalName(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);
            db.ExecuteSQL("CREATE VIEW big_customers AS SELECT id FROM customers");

            var tables = ((IMetadataProvider)db).GetTables().ToDictionary(static t => t.Name, StringComparer.OrdinalIgnoreCase);

            Assert.Equal(("sales", "orders"), (tables["sales.orders"].Schema, tables["sales.orders"].LocalName));
            Assert.Equal(("public", "customers"), (tables["customers"].Schema, tables["customers"].LocalName));
            Assert.Equal(("newschema", "t2"), (tables["newschema.t2"].Schema, tables["newschema.t2"].LocalName));
            Assert.Equal(("public", "big_customers"), (tables["big_customers"].Schema, tables["big_customers"].LocalName));

            // Name stays the canonical identifier the other members accept.
            Assert.Equal(3, ((IMetadataProvider)db).GetColumns(tables["sales.orders"].Name).Count);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ImpliedSchema_IsListedAndSurvivesReopen(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);

            string[] expected = ["public", "information_schema", "pg_catalog", "newschema", "sales"];
            Assert.Equal(expected, ((IMetadataProvider)db).GetSchemas());
            Assert.Equal(expected, Rows(db, "SELECT schema_name FROM information_schema.schemata"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            Assert.Equal(
                ["public", "information_schema", "pg_catalog", "newschema", "sales"],
                ((IMetadataProvider)reopened).GetSchemas());
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ImpliedSchema_DropsLikeACreatedOne(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);

            var refused = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DROP SCHEMA newschema"));
            Assert.Contains("not empty", refused.Message, StringComparison.OrdinalIgnoreCase);

            db.ExecuteSQL("DROP SCHEMA newschema CASCADE");

            Assert.DoesNotContain("newschema", ((IMetadataProvider)db).GetSchemas());
            Assert.DoesNotContain(((IMetadataProvider)db).GetTables(), static t => t.Name == "newschema.t2");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void RenameTo_AnUnqualifiedName_StaysInTheSchema(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);
            db.ExecuteSQL("INSERT INTO sales.orders (id, amount, code) VALUES (1, 10, 'a')");

            // PostgreSQL renames within the schema; the table used to move to public as a bare orders2.
            db.ExecuteSQL("ALTER TABLE sales.orders RENAME TO orders2");

            Assert.Equal(["1|10"], Rows(db, "SELECT id, amount FROM sales.orders2"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            var tables = ((IMetadataProvider)reopened).GetTables();
            Assert.Contains(tables, static t => t.Name == "sales.orders2" && t.Schema == "sales" && t.LocalName == "orders2");
            Assert.DoesNotContain(tables, static t => t.Name == "orders2");
            Assert.Equal(["1|10"], Rows(reopened, "SELECT id, amount FROM sales.orders2"));

            var sql = Assert.Single(Rows(reopened, "SELECT sql FROM sqlite_master WHERE name = 'sales.orders2'"));
            Assert.StartsWith("CREATE TABLE sales.\"orders2\"", sql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Triggers_ReportTheTablesSchema(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Setup(db);
            db.ExecuteSQL("CREATE TABLE audit (n INTEGER)");
            db.ExecuteSQL("CREATE TRIGGER orders_audit AFTER INSERT ON sales.orders BEGIN INSERT INTO audit VALUES (1); END");

            Assert.Equal(
                ["sales|sales|orders"],
                Rows(db, "SELECT trigger_schema, event_object_schema, event_object_table FROM information_schema.triggers " +
                    "WHERE trigger_name = 'orders_audit'"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CreateIndex_OnAQualifiedTable_IsRecordedAndReported(bool singleFile)
    {
        // Single-file storage matched the table name with a pattern that took no dot, so the statement succeeded and
        // created nothing; and it had no GetIndexes, so no index of it reached gRPC or the PostgreSQL-wire catalog.
        var db = Open(singleFile);
        try
        {
            Setup(db);
            db.ExecuteSQL("CREATE INDEX idx_orders_amount ON sales.orders (amount)");
            AssertIndexed(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            AssertIndexed(reopened);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }

        static void AssertIndexed(IDatabase db)
        {
            Assert.Contains(((IMetadataProvider)db).GetIndexes("sales.orders"),
                static i => i.Name == "idx_orders_amount" && i.Column == "amount" && i.Table == "sales.orders");
            Assert.Contains(Rows(db, "PRAGMA index_list(sales.orders)"), static r => r.Contains("idx_orders_amount", StringComparison.Ordinal));
        }
    }
}
