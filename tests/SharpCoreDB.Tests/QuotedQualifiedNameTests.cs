// <copyright file="QuotedQualifiedNameTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #874, section 2 wish 4: each part of a schema-qualified name may be quoted on its own. <c>CREATE TABLE
/// sales.orders</c> registers <c>sales.orders</c>; <c>"sales"."orders"</c>, <c>[sales].[orders]</c>,
/// <c>`sales`.`orders`</c>, <c>sales."orders"</c> and <c>"sales".orders</c> name the same table in every statement.
/// Before, directory storage read <c>"sales"."orders"</c> as the table <c>sales</c> (CREATE TABLE made a table called
/// <c>sales</c>) and single-file storage answered <c>no such table: sales</c>.
/// </summary>
public sealed class QuotedQualifiedNameTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_QuotedQualified_{Guid.NewGuid():N}");

    public QuotedQualifiedNameTests()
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

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static row =>
            string.Join("|", row.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "NULL")))];

    private static long Count(IDatabase db, string table) =>
        Convert.ToInt64(db.ExecuteQuery($"SELECT COUNT(*) AS n FROM {table}")[0]["n"], CultureInfo.InvariantCulture);

    private static void Using(IDatabase db, Action<IDatabase> body)
    {
        try
        {
            body(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    public static TheoryData<bool, string> Spellings
    {
        get
        {
            var data = new TheoryData<bool, string>();
            string[] spellings =
            [
                "sales.orders", "\"sales\".\"orders\"", "sales.\"orders\"", "\"sales\".orders", "[sales].[orders]",
                "`sales`.`orders`", "\"sales.orders\"",
            ];
            foreach (var singleFile in new[] { false, true })
            {
                foreach (var spelling in spellings)
                {
                    data.Add(singleFile, spelling);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public void EverySpelling_NamesTheSameTable_InDml(bool singleFile, string name)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER)");

            db.ExecuteSQL($"INSERT INTO {name} (id, amount) VALUES (1, 10)");
            db.ExecuteSQL($"INSERT INTO {name} (id, amount) VALUES (2, 20)");
            db.ExecuteSQL($"UPDATE {name} SET amount = 11 WHERE id = 1");
            db.ExecuteSQL($"DELETE FROM {name} WHERE id = 2");

            Assert.Equal(["1|11"], Rows(db, $"SELECT * FROM {name}"));
            Assert.Equal(["11"], Rows(db, $"SELECT o.amount FROM {name} o WHERE o.id = 1"));
            Assert.Equal(["11"], Rows(db, $"SELECT o.amount FROM {name} AS o WHERE \"o\".\"id\" = 1"));
            Assert.Equal(1, Count(db, "sales.orders"));
            Assert.Equal(["sales|orders"], Rows(db, "SELECT table_schema, table_name FROM information_schema.tables"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CreateTable_QuotedParts_RegistersTheQualifiedName_AndSurvivesReopen(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE \"sales\".\"orders\" (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL("CREATE TABLE [hr].[staff] (id INTEGER PRIMARY KEY)");
            db.ExecuteSQL("CREATE TABLE `ops`.`jobs` (id INTEGER PRIMARY KEY)");
            db.ExecuteSQL("INSERT INTO \"sales\".\"orders\" (id, amount) VALUES (1, 10)");
            db.Flush();
        });

        Using(Open(singleFile), db =>
        {
            Assert.Equal(
                ["hr|staff", "ops|jobs", "sales|orders"],
                Rows(db, "SELECT table_schema, table_name FROM information_schema.tables ORDER BY table_schema"));
            Assert.Equal(["1|10"], Rows(db, "SELECT * FROM sales.orders"));
            Assert.Equal(["1|10"], Rows(db, "SELECT * FROM \"sales\".\"orders\""));
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER)"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void PartWithASpace_NamesTheTable_InEveryStatement(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE \"my schema\".\"my table\" (id INTEGER PRIMARY KEY, \"my col\" INTEGER)");
            db.ExecuteSQL("INSERT INTO \"my schema\".\"my table\" (id, \"my col\") VALUES (1, 2)");
            db.ExecuteSQL("UPDATE \"my schema\".\"my table\" SET \"my col\" = 3 WHERE id = 1");
            db.ExecuteSQL("CREATE INDEX ix_my ON \"my schema\".\"my table\" (\"my col\")");
            db.ExecuteSQL("ALTER TABLE \"my schema\".\"my table\" ADD COLUMN extra INTEGER");

            Assert.Equal(["my schema|my table"], Rows(db, "SELECT table_schema, table_name FROM information_schema.tables"));
            Assert.Equal(["3"], Rows(db, "SELECT \"my schema\".\"my table\".\"my col\" FROM \"my schema\".\"my table\""));
            Assert.Equal(["3"], Rows(db, "SELECT q.\"my col\" FROM \"my schema\".\"my table\" q"));
            Assert.Equal(1, Count(db, "\"my schema.my table\""));
            Assert.Equal(
                ["id", "my col", "extra"],
                db.ExecuteQuery("PRAGMA table_info(\"my schema\".\"my table\")").Select(static r => (string)r["name"]).ToList());

            db.ExecuteSQL("DELETE FROM \"my schema\".\"my table\" WHERE id = 1");
            Assert.Equal(0, Count(db, "\"my schema\".\"my table\""));
            db.ExecuteSQL("DROP TABLE \"my schema\".\"my table\"");
            Assert.Empty(Rows(db, "SELECT table_name FROM information_schema.tables"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void JoinsViewsTriggersAndForeignKeys_ReadQuotedParts(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE \"sales\".\"orders\" (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL("CREATE TABLE \"sales\".\"lines\" (id INTEGER PRIMARY KEY, " +
                "order_id INTEGER REFERENCES \"sales\".\"orders\"(id))");
            db.ExecuteSQL("CREATE TABLE audit (msg TEXT)");
            db.ExecuteSQL("CREATE TRIGGER trg_orders AFTER INSERT ON \"sales\".\"orders\" " +
                "BEGIN INSERT INTO audit (msg) VALUES ('order'); END");
            db.ExecuteSQL("CREATE VIEW big_orders AS SELECT id, amount FROM \"sales\".\"orders\" WHERE amount > 10");

            db.ExecuteSQL("INSERT INTO [sales].[orders] (id, amount) VALUES (1, 10)");
            db.ExecuteSQL("INSERT INTO `sales`.`orders` (id, amount) VALUES (2, 20)");
            db.ExecuteSQL("INSERT INTO \"sales\".\"lines\" (id, order_id) VALUES (7, 2)");

            Assert.Equal(["order", "order"], Rows(db, "SELECT msg FROM audit"));
            Assert.Equal(["2|20"], Rows(db, "SELECT * FROM big_orders"));
            Assert.Equal(
                ["2|7"],
                Rows(db, "SELECT o.id, l.id FROM \"sales\".\"orders\" o JOIN \"sales\".\"lines\" l ON \"l\".\"order_id\" = \"o\".\"id\""));
            Assert.Equal(
                ["2|7"],
                Rows(db, "SELECT o.id, l.id FROM \"sales\".\"orders\" o, [sales].[lines] l WHERE l.order_id = o.id"));
            Assert.Throws<InvalidOperationException>(() =>
                db.ExecuteSQL("INSERT INTO \"sales\".\"lines\" (id, order_id) VALUES (8, 99)"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void QualifiedColumns_AreStillColumns(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, col TEXT)");
            db.ExecuteSQL("INSERT INTO sales.orders (id, amount) VALUES (1, 10)");
            db.ExecuteSQL("INSERT INTO t (id, col) VALUES (1, '\"sales\".\"orders\"')");

            // A string literal holding the quoted spelling is data.
            Assert.Equal(["\"sales\".\"orders\""], Rows(db, "SELECT \"t\".\"col\" FROM t"));
            Assert.Equal(["\"sales\".\"orders\""], Rows(db, "SELECT t.col FROM \"t\" WHERE \"t\".\"id\" = 1"));
            // Three parts: schema, table, column.
            Assert.Equal(["10"], Rows(db, "SELECT \"sales\".\"orders\".\"amount\" FROM \"sales\".\"orders\""));
            Assert.Equal(["10"], Rows(db, "SELECT sales.orders.amount FROM sales.orders WHERE \"sales\".\"orders\".\"id\" = 1"));
            Assert.Equal(["1|10"], Rows(db, "SELECT \"sales\".\"orders\".* FROM \"sales\".\"orders\""));
            Assert.Equal(["1|10"], Rows(db, "SELECT \"o\".* FROM \"sales\".\"orders\" o"));
            // A CTE and the information schema, quoted the same way.
            Assert.Equal(["1"], Rows(db, "WITH c AS (SELECT * FROM \"sales\".\"orders\") SELECT COUNT(*) FROM c"));
            Assert.Equal(
                ["2"],
                Rows(db, "SELECT COUNT(*) FROM \"information_schema\".\"tables\""));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void AlterTruncateAndDropSchema_ReadQuotedParts(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE \"sales\".\"orders\" (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL("INSERT INTO \"sales\".\"orders\" (id, amount) VALUES (1, 10)");

            db.ExecuteSQL("ALTER TABLE \"sales\".\"orders\" ADD COLUMN note TEXT");
            db.ExecuteSQL("ALTER TABLE [sales].[orders] RENAME COLUMN note TO remark");
            db.ExecuteSQL("ALTER TABLE `sales`.`orders` DROP COLUMN remark");
            db.ExecuteSQL("ALTER TABLE \"sales\".\"orders\" RENAME TO orders2");
            Assert.Equal(["sales|orders2"], Rows(db, "SELECT table_schema, table_name FROM information_schema.tables"));
            Assert.Equal(["1|10"], Rows(db, "SELECT * FROM \"sales\".\"orders2\""));

            db.ExecuteSQL("TRUNCATE TABLE \"sales\".\"orders2\"");
            Assert.Equal(0, Count(db, "\"sales\".\"orders2\""));

            db.ExecuteSQL("DROP SCHEMA \"sales\" CASCADE");
            Assert.Empty(Rows(db, "SELECT table_name FROM information_schema.tables"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ParametersAndBatches_ReadQuotedParts(bool singleFile)
    {
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE \"sales\".\"orders\" (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL(
                "INSERT INTO \"sales\".\"orders\" (id, amount) VALUES (@id, @amount)",
                new Dictionary<string, object?> { ["@id"] = 1, ["@amount"] = 10 });
            db.ExecuteBatchSQL(
            [
                "INSERT INTO \"sales\".\"orders\" (id, amount) VALUES (2, 20)",
                "INSERT INTO [sales].[orders] (id, amount) VALUES (3, 30)",
            ]);

            Assert.Equal(
                ["20"],
                Rows(db, "SELECT amount FROM \"sales\".\"orders\" WHERE id = 2"));
            Assert.Equal(
                ["30"],
                db.ExecuteQuery(
                    "SELECT amount FROM `sales`.`orders` WHERE id = @id",
                    new Dictionary<string, object?> { ["@id"] = 3 })
                    .Select(static r => Convert.ToString(r["amount"], CultureInfo.InvariantCulture)!).ToList());
            Assert.Equal(3, Count(db, "sales.orders"));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void GetCreateTableScript_QuotesEachPart_AndReExecutes(bool singleFile)
    {
        string orders = string.Empty;
        string items = string.Empty;
        Using(Open(singleFile), db =>
        {
            db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER)");
            db.ExecuteSQL("CREATE TABLE \"my schema\".\"order items\" (id INTEGER PRIMARY KEY, " +
                "order_id INTEGER REFERENCES sales.orders(id))");
            var meta = (IMetadataProvider)db;
            orders = meta.GetCreateTableScript("sales.orders")!;
            items = meta.GetCreateTableScript("my schema.order items")!;
        });

        Assert.StartsWith("CREATE TABLE sales.orders (", orders, StringComparison.Ordinal);
        Assert.StartsWith("CREATE TABLE \"my schema\".\"order items\" (", items, StringComparison.Ordinal);
        Assert.Contains("REFERENCES sales.orders(id)", items, StringComparison.Ordinal);

        var copyPath = Path.Combine(_root, singleFile ? "copy.scdb" : "copy");
        Using(_factory.Create(copyPath, "pw"), db =>
        {
            db.ExecuteSQL(orders.TrimEnd(';'));
            db.ExecuteSQL(items.TrimEnd(';'));
            Assert.Equal(
                ["my schema|order items", "sales|orders"],
                Rows(db, "SELECT table_schema, table_name FROM information_schema.tables ORDER BY table_schema"));
            var meta = (IMetadataProvider)db;
            Assert.Equal(orders, meta.GetCreateTableScript("sales.orders"));
            Assert.Equal(items, meta.GetCreateTableScript("my schema.order items"));
        });
    }
}
