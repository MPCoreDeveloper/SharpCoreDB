// <copyright file="SchemaCollectionsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Data;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #676, item 1: a schema tool asks for <c>Indexes</c>, <c>DataTypes</c> and <c>Columns</c> before it asks for
/// anything else. The first two threw <see cref="ArgumentException"/> and the third returned nothing without a table
/// restriction, so a tool could not list a database it had never seen.
/// </summary>
public sealed class SchemaCollectionsTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public SchemaCollectionsTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Schema_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    /// <summary>Builds a small database and reopens it through the provider, the way a tool would find it.</summary>
    private static string Seed(DatabaseFactory factory, string root, out string password)
    {
        password = "schema-password";

        // Directory layout on purpose: it persists the whole catalogue (key, index definitions), which is what a schema
        // tool compares across sessions. The single-file layout is covered separately, for the "does not throw" promise.
        var path = Path.Combine(root, "schema");
        var db = factory.Create(path, password);
        db.ExecuteSQL("CREATE TABLE authors (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TABLE books (id INTEGER PRIMARY KEY, title TEXT, pages INTEGER)");
        db.ExecuteSQL("CREATE INDEX idx_books_pages ON books(pages)");
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    private static SharpCoreDBConnection Open(string path, string password)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={password}");
        connection.Open();
        return connection;
    }

    [Fact]
    public void Columns_WithoutRestriction_ListsEveryColumnOfEveryTable()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var columns = connection.GetSchema("Columns");

        Assert.Equal(5, columns.Rows.Count);
        Assert.Equal(
            ["authors", "books"],
            columns.Rows.Cast<DataRow>().Select(row => (string)row["TABLE_NAME"]).Distinct().OrderBy(name => name).ToArray());
        Assert.Equal(
            ["id", "pages", "title"],
            columns.Rows.Cast<DataRow>()
                .Where(row => (string)row["TABLE_NAME"] == "books")
                .Select(row => (string)row["COLUMN_NAME"])
                .OrderBy(name => name)
                .ToArray());
    }

    [Fact]
    public void Columns_WithRestriction_ListsOnlyThatTable()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var columns = connection.GetSchema("Columns", ["authors"]);

        Assert.Equal(2, columns.Rows.Count);
        Assert.All(columns.Rows.Cast<DataRow>(), row => Assert.Equal("authors", (string)row["TABLE_NAME"]));
    }

    [Fact]
    public void Indexes_ReportsThePrimaryKey()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var indexes = connection.GetSchema("Indexes", ["authors"]);

        var key = Assert.Single(indexes.Rows.Cast<DataRow>(), row => (bool)row["IS_PRIMARY_KEY"]);
        Assert.Equal("authors", (string)key["TABLE_NAME"]);

        // Issue #1061: the key's own index is named <table>_pkey, so two tables' keys cannot share a name.
        Assert.Equal("authors_pkey", (string)key["INDEX_NAME"]);
        Assert.Equal("id", (string)key["COLUMN_NAME"]);
        Assert.Equal("BTREE", (string)key["INDEX_TYPE"]);
        Assert.True((bool)key["IS_UNIQUE"]);
    }

    [Fact]
    public void Indexes_ReportsADeclaredIndexAfterAReopen()
    {
        // The catalogue is read from what the database persisted, which is the point: a tool that finds a database on a
        // disk must see the same indexes as the process that declared them.
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var declared = Assert.Single(
            connection.GetSchema("Indexes", ["books"]).Rows.Cast<DataRow>(),
            row => (string)row["INDEX_NAME"] == "idx_books_pages");

        Assert.Equal("pages", (string)declared["COLUMN_NAME"]);
        Assert.False((bool)declared["IS_PRIMARY_KEY"]);
    }

    [Fact]
    public void Indexes_WithoutRestriction_CoversEveryTable()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var indexes = connection.GetSchema("Indexes");

        Assert.Equal(
            ["authors", "books"],
            indexes.Rows.Cast<DataRow>().Select(row => (string)row["TABLE_NAME"]).Distinct().OrderBy(name => name).ToArray());
    }

    [Fact]
    public void DataTypes_ListsTheDdlTypesWithTheirClrType()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var types = connection.GetSchema("DataTypes");

        var names = types.Rows.Cast<DataRow>().Select(row => (string)row["TYPE_NAME"]).ToArray();
        Assert.Contains("INTEGER", names);
        Assert.Contains("TEXT", names);
        Assert.Contains("VECTOR", names);
        Assert.All(types.Rows.Cast<DataRow>(), row => Assert.True((bool)row["IS_SUPPORTED"]));

        var integer = Assert.Single(types.Rows.Cast<DataRow>(), row => (string)row["TYPE_NAME"] == "INTEGER");
        Assert.Equal("System.Int32", (string)integer["DATA_TYPE"]);
        Assert.Equal("INTEGER", (string)integer["CREATE_FORMAT"]);

        var text = Assert.Single(types.Rows.Cast<DataRow>(), row => (string)row["TYPE_NAME"] == "TEXT");
        Assert.Equal("'", (string)text["LITERAL_PREFIX"]);
    }

    [Fact]
    public void MetaDataCollections_AdvertisesIndexesAndDataTypes()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        var advertised = connection.GetSchema("MetaDataCollections")
            .Rows.Cast<DataRow>()
            .Select(row => (string)row["CollectionName"])
            .ToArray();

        Assert.Contains("Indexes", advertised);
        Assert.Contains("DataTypes", advertised);
    }

    [Fact]
    public void Indexes_OnASingleFileDatabase_AnswersInsteadOfThrowing()
    {
        // Issue #676 names this collection as one that threw; a single-file database answers too, with what it persisted.
        var path = Path.Combine(_root, "single.scdb");
        var db = _factory.Create(path, "schema-password");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();

        using var connection = Open(path, "schema-password");
        var indexes = connection.GetSchema("Indexes");

        Assert.Equal(["TABLE_NAME", "INDEX_NAME", "COLUMN_NAME", "INDEX_TYPE", "IS_UNIQUE", "IS_PRIMARY_KEY"],
            indexes.Columns.Cast<DataColumn>().Select(column => column.ColumnName).ToArray());
    }

    [Fact]
    public void AnUnknownCollection_StillThrowsArgumentException()
    {
        var path = Seed(_factory, _root, out var password);
        using var connection = Open(path, password);

        Assert.Throws<ArgumentException>(() => connection.GetSchema("NoSuchCollection"));
    }
}
