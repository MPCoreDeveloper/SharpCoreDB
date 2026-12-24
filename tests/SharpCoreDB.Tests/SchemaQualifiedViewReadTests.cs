// <copyright file="SchemaQualifiedViewReadTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A view created in a schema (<c>CREATE VIEW sales.big_orders …</c>) is read by its qualified name, bare or quoted
/// (<c>FROM sales.big_orders</c>, <c>FROM "sales"."big_orders"</c>), alone, with an alias and in a join, on both storage
/// layouts and after a reopen. Before this the view expansion matched only an unqualified name, so the view could be
/// created and listed but every read failed with <c>Unexpected trailing content: '.big_orders'</c>; a database tool
/// opening the view's rows hit it at once. A view over a table in a schema (<c>SELECT * FROM sales.orders</c>) reports that
/// table's columns; it reported none, as only the name's last part was looked up. A procedure created in a schema is listed in that schema by
/// <c>information_schema.routines</c> and <c>parameters</c>, not in <c>public</c> under its qualified name.
/// </summary>
public sealed class SchemaQualifiedViewReadTests : IDisposable
{
    private const string DirectoryMode = "directory";
    private const string SingleFileMode = "single-file";

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_SchemaView_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public SchemaQualifiedViewReadTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [InlineData(DirectoryMode)]
    [InlineData(SingleFileMode)]
    public void Select_SchemaQualifiedView_ReadsItsRows_BareQuotedAliasedJoinedAndAfterReopen(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, customer TEXT, qty INTEGER)");
        db.ExecuteSQL("INSERT INTO sales.orders VALUES (1, 'Ann', 12), (2, 'Bob', 3), (3, 'Cy', 20)");
        db.ExecuteSQL("CREATE VIEW sales.big_orders AS SELECT id, customer, qty FROM sales.orders WHERE qty > 10");

        AssertReads(db);
        Close(db);

        AssertReads(Open(mode));
    }

    [Theory]
    [InlineData(DirectoryMode)]
    [InlineData(SingleFileMode)]
    public void InformationSchemaRoutines_ProcedureInASchema_IsListedThereUnderItsBareName(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, note TEXT)");
        db.ExecuteSQL("CREATE PROCEDURE sales.reset_note @id INTEGER BEGIN UPDATE sales.orders SET note = 'none' WHERE id = @id END");
        db.ExecuteSQL("CREATE PROCEDURE touch_all BEGIN UPDATE sales.orders SET note = note END");

        var routines = Lines(db.ExecuteQuery(
            "SELECT routine_schema, routine_name, specific_schema, specific_name FROM information_schema.routines ORDER BY routine_name"));
        var parameters = Lines(db.ExecuteQuery(
            "SELECT specific_schema, specific_name FROM information_schema.parameters"));

        Assert.Equal(["sales|reset_note|sales|reset_note", "public|touch_all|public|touch_all"], routines);
        Assert.Equal(["sales|reset_note"], parameters);
    }

    [Theory]
    [InlineData(DirectoryMode)]
    [InlineData(SingleFileMode)]
    public void GetViews_ViewOverATableInASchema_ReportsTheTablesColumns(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, customer TEXT, qty INTEGER)");
        db.ExecuteSQL("CREATE VIEW sales.all_orders AS SELECT * FROM sales.orders");
        db.ExecuteSQL("CREATE VIEW sales.quoted_orders AS SELECT orders.* FROM \"sales\".\"orders\"");

        var views = ((IMetadataProvider)db).GetViews();

        foreach (var name in new[] { "sales.all_orders", "sales.quoted_orders" })
        {
            var columns = views.Single(v => v.Name == name).Columns;
            Assert.Equal(["id", "customer", "qty"], columns.Select(static c => c.Name));
            Assert.Equal(["Integer", "String", "Integer"], columns.Select(static c => c.DataType));
        }
    }

    private static void AssertReads(IDatabase db)
    {
        Assert.Equal(["1|Ann|12", "3|Cy|20"], Lines(db.ExecuteQuery("SELECT * FROM sales.big_orders ORDER BY id")));
        Assert.Equal(["1|Ann|12", "3|Cy|20"], Lines(db.ExecuteQuery("SELECT * FROM \"sales\".\"big_orders\" ORDER BY 1")));
        Assert.Equal(["Ann", "Cy"], Lines(db.ExecuteQuery("SELECT b.customer FROM sales.big_orders b ORDER BY b.id")));
        Assert.Equal(["Cy"], Lines(db.ExecuteQuery("SELECT big_orders.customer FROM sales.big_orders WHERE big_orders.qty > 15")));
        Assert.Equal(["Ann|12", "Cy|20"], Lines(db.ExecuteQuery(
            "SELECT o.customer, v.qty FROM sales.orders o JOIN sales.big_orders AS v ON v.id = o.id ORDER BY o.id")));
        Assert.Equal(["2"], Lines(db.ExecuteQuery("SELECT COUNT(*) FROM \"sales\".big_orders")));
    }

    private IDatabase Open(string mode)
    {
        var db = mode == SingleFileMode
            ? _factory.CreateWithOptions(Path.Combine(_root, "db.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(_root, "db_dir"), "pw");
        _opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        _opened.Remove(db);
        (db as IDisposable)?.Dispose();
    }

    private static List<string> Lines(List<Dictionary<string, object>> rows) =>
        [.. rows.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture))))];
}
