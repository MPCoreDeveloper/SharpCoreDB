// <copyright file="ProviderSchemaCollectionsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Data;
using System.IO;
using System.Linq;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #574, the provider half: <c>GetSchema</c> answered <c>MetaDataCollections</c>, <c>Tables</c> and
/// <c>Columns</c> only, so an ADO.NET consumer — SCDMS among them — could not read a foreign key, a CHECK
/// constraint or a scriptable <c>CREATE TABLE</c> and had to mark its DDL "approximate".
/// <para>
/// These cases run the consumer's shape: open a provider connection, create the DDL, then read the new
/// collections and assert the values the engine's metadata contract reports.
/// </para>
/// </summary>
public sealed class ProviderSchemaCollectionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Provider574_{Guid.NewGuid():N}");

    public ProviderSchemaCollectionsTests() => Directory.CreateDirectory(this._root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory; the pool may still hold the file open.
        }
    }

    [Fact]
    public void GetSchema_MetaDataCollections_ListsTheConstraintCollections()
    {
        using var connection = Open("meta");

        var collections = connection.GetSchema("MetaDataCollections")
            .Rows.Cast<DataRow>()
            .Select(row => (string)row["CollectionName"])
            .ToArray();

        Assert.Contains("Constraints", collections);
        Assert.Contains("ForeignKeys", collections);
        Assert.Contains("CheckConstraints", collections);
        Assert.Contains("TableScripts", collections);
    }

    [Fact]
    public void GetSchema_Constraints_ReportsTheForeignKeyTargetAndItsActions()
    {
        using var connection = OpenWithOrders();

        var rows = connection.GetSchema("Constraints").Rows.Cast<DataRow>()
            .Where(row => (string)row["TABLE_NAME"] == "orders")
            .ToArray();

        var foreignKey = Assert.Single(rows, row => (string)row["CONSTRAINT_TYPE"] == "FOREIGN KEY");
        Assert.Equal("customer_id", foreignKey["COLUMNS"]);
        Assert.Equal("customers", foreignKey["REFERENCED_TABLE_NAME"]);
        Assert.Equal("id", foreignKey["REFERENCED_COLUMN_NAME"]);
        Assert.Equal("CASCADE", foreignKey["ON_DELETE"]);
        Assert.Equal("RESTRICT", foreignKey["ON_UPDATE"]);

        Assert.Contains(rows, row => (string)row["CONSTRAINT_TYPE"] == "PRIMARY KEY");
        Assert.Contains(rows, row => (string)row["CONSTRAINT_TYPE"] == "CHECK");
    }

    [Fact]
    public void GetSchema_ForeignKeys_ReportsOneRowPerConstrainedColumn()
    {
        using var connection = OpenWithOrders();

        var row = Assert.Single(connection.GetSchema("ForeignKeys").Rows.Cast<DataRow>());

        Assert.Equal("orders", row["TABLE_NAME"]);
        Assert.Equal("customer_id", row["COLUMN_NAME"]);
        Assert.Equal("customers", row["REFERENCED_TABLE_NAME"]);
        Assert.Equal("id", row["REFERENCED_COLUMN_NAME"]);
    }

    [Fact]
    public void GetSchema_CheckConstraints_ReportsAColumnLevelExpression()
    {
        using var connection = OpenWithOrders();

        var row = Assert.Single(connection.GetSchema("CheckConstraints").Rows.Cast<DataRow>());

        Assert.Equal("orders", row["TABLE_NAME"]);
        Assert.Equal("quantity", row["COLUMN_NAME"]);
        Assert.Equal("quantity > 0", row["CHECK_EXPRESSION"]);
    }

    [Fact]
    public void GetSchema_WithATableRestriction_NarrowsTheConstraintCollections()
    {
        using var connection = OpenWithOrders();

        var scoped = connection.GetSchema("Constraints", ["customers"]);
        var all = connection.GetSchema("Constraints");

        Assert.True(scoped.Rows.Count < all.Rows.Count);
        Assert.All(scoped.Rows.Cast<DataRow>(), row => Assert.Equal("customers", (string)row["TABLE_NAME"]));
    }

    [Fact]
    public void GetSchema_TableScripts_ReturnsTheRoundTripDdl()
    {
        using var connection = OpenWithOrders();

        var row = Assert.Single(
            connection.GetSchema("TableScripts").Rows.Cast<DataRow>(),
            candidate => (string)candidate["TABLE_NAME"] == "orders");

        var script = (string)row["CREATE_TABLE_SCRIPT"];
        Assert.Contains("CREATE TABLE orders", script, StringComparison.Ordinal);
        Assert.Contains("PRIMARY KEY", script, StringComparison.Ordinal);
        Assert.Contains("REFERENCES customers(id)", script, StringComparison.Ordinal);
        Assert.Contains("CHECK (quantity > 0)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void GetSchema_Columns_ReportsTheKeyIdentityAndTheDefault()
    {
        using var connection = OpenWithOrders();

        var rows = connection.GetSchema("Columns", ["orders"]).Rows.Cast<DataRow>().ToArray();

        Assert.True((bool)rows.Single(row => (string)row["COLUMN_NAME"] == "id")["IS_PRIMARY_KEY"]);
        Assert.False((bool)rows.Single(row => (string)row["COLUMN_NAME"] == "quantity")["IS_PRIMARY_KEY"]);
        Assert.Equal("0", rows.Single(row => (string)row["COLUMN_NAME"] == "quantity")["DEFAULT_VALUE"]?.ToString());
    }

    [Fact]
    public void GetSchema_WithAnUnknownCollection_Throws()
    {
        using var connection = Open("unknown");

        Assert.Throws<ArgumentException>(() => connection.GetSchema("NoSuchCollection"));
    }

    private SharpCoreDBConnection Open(string name)
    {
        var connection = new SharpCoreDBConnection($"Path={Path.Combine(this._root, name)};Password=pw");
        connection.Open();
        return connection;
    }

    private SharpCoreDBConnection OpenWithOrders()
    {
        var connection = Open("orders");

        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE customers (id INTEGER PRIMARY KEY)";
        command.ExecuteNonQuery();

        command.CommandText =
            "CREATE TABLE orders (" +
            "id INTEGER PRIMARY KEY, " +
            "customer_id INTEGER, " +
            "quantity INTEGER DEFAULT 0 CHECK (quantity > 0), " +
            "FOREIGN KEY (customer_id) REFERENCES customers(id) ON DELETE CASCADE)";
        command.ExecuteNonQuery();

        return connection;
    }
}
