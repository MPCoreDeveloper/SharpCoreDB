// <copyright file="InformationSchemaColumnsSchemaTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The engine's <c>information_schema.columns</c>, which the PostgreSQL wire now serves as is: a table without a
/// primary key does not list its internal <c>_rowid</c> key (GetColumns and PRAGMA table_info hide it), a column's
/// collation is reported, and a view over a schema-qualified table (<c>FROM sales.orders</c>) takes its columns' types
/// from that table — the view's source was looked up under its local name and every column came out as text. Every
/// case runs on directory and single-file storage, with a reopen.
/// </summary>
public sealed class InformationSchemaColumnsSchemaTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IsColumns_{Guid.NewGuid():N}");

    public InformationSchemaColumnsSchemaTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Columns_TableWithoutPrimaryKey_HidesTheRowIdAndReportsTheCollation_AfterReopenToo(string mode)
    {
        var path = PathFor(mode);
        await using (var db = Open(mode, path))
        {
            db.ExecuteSQL("CREATE TABLE tags (label TEXT COLLATE NOCASE, weight REAL)");
            AssertTagColumns(db);
            db.Flush();
        }

        await using var reopened = Open(mode, path);
        AssertTagColumns(reopened);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Columns_ViewOverASchemaQualifiedTable_TakesTheBaseColumnTypes_AfterReopenToo(string mode)
    {
        var path = PathFor(mode);
        await using (var db = Open(mode, path))
        {
            db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, amount INTEGER, note TEXT)");
            db.ExecuteSQL("CREATE VIEW sales.big_orders AS SELECT id, amount, note FROM sales.orders WHERE amount > 100");
            db.ExecuteSQL("CREATE VIEW all_orders AS SELECT orders.* FROM \"sales\".\"orders\"");
            AssertViewColumns(db);
            db.Flush();
        }

        await using var reopened = Open(mode, path);
        AssertViewColumns(reopened);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // A file a finalizer still holds is not a test failure.
        }
    }

    private static void AssertTagColumns(IDatabase db)
    {
        Assert.Equal(
            ["public|tags|label|2|text|NOCASE", "public|tags|weight|3|double precision|"],
            Lines(db.ExecuteQuery(
                "SELECT table_schema, table_name, column_name, ordinal_position, data_type, collation_name " +
                "FROM information_schema.columns WHERE table_name = 'tags' ORDER BY ordinal_position")));
    }

    private static void AssertViewColumns(IDatabase db)
    {
        Assert.Equal(
            ["sales|big_orders|id|integer", "sales|big_orders|amount|integer", "sales|big_orders|note|text"],
            Lines(db.ExecuteQuery(
                "SELECT table_schema, table_name, column_name, data_type FROM information_schema.columns " +
                "WHERE table_name = 'big_orders' ORDER BY ordinal_position")));
        Assert.Equal(
            ["public|all_orders|id|integer", "public|all_orders|amount|integer", "public|all_orders|note|text"],
            Lines(db.ExecuteQuery(
                "SELECT table_schema, table_name, column_name, data_type FROM information_schema.columns " +
                "WHERE table_name = 'all_orders' ORDER BY ordinal_position")));
        var view = Assert.Single(((IMetadataProvider)db).GetViews(), static v => v.Name == "sales.big_orders");
        Assert.Equal(["Integer", "Integer", "String"], view.Columns.Select(static c => c.DataType));
    }

    private static List<string> Lines(List<Dictionary<string, object>> rows) =>
        [.. rows.Select(static r => string.Join("|", r.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture))))];

    private string PathFor(string mode) =>
        Path.Combine(_root, mode == "single-file" ? "db.scdb" : "db");

    private IDatabase Open(string mode, string path) =>
        mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");
}
