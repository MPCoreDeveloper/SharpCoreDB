// <copyright file="PostgresPhase3Tests.cs" company="MPCoreDeveloper">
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

/// <summary>Phase 3 PostgreSQL profile completion: dollar quotes, $n parameters, DELETE USING, sequences, NULL
/// ordering and case-sensitive LIKE.</summary>
public sealed class PostgresPhase3Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_PG3_{Guid.NewGuid():N}");

    public PostgresPhase3Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        _provider.Dispose();
    }

    private IDatabase Open(bool singleFile) => _factory.Create(
        Path.Combine(_root, singleFile ? "pg3.scdb" : "pg3dir"), "pw",
        config: new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres });

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresDollarQuotedStrings_AreReadAsLiterals(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var raw = db.ExecuteQuery("SELECT 'hello ''world''' AS a").Single();
            Assert.Equal("hello 'world'", Text(raw["a"]));
            var row = db.ExecuteQuery("SELECT $$hello 'world'$$ AS a, $tag$line1\nline2$tag$ AS b").Single();
            Assert.Equal("hello 'world'", Text(row["a"]));
            Assert.Equal("line1\nline2", Text(row["b"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresPositionalDollarParameters_BindById(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");
            var rows = db.ExecuteQuery(
                "SELECT id, name FROM t WHERE id = $1",
                new Dictionary<string, object?> { ["1"] = 2 });
            Assert.Equal(["2|b"], rows.Select(static r => $"{r["id"]}|{r["name"]}"));
            db.ExecuteSQL(
                "INSERT INTO t (id, name) VALUES ($1, $2)",
                new Dictionary<string, object?> { ["1"] = 3, ["2"] = "c" });
            Assert.Equal(["3|c"], db.ExecuteQuery("SELECT id, name FROM t WHERE id = 3")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresDeleteUsing_DeletesMatchedRows(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("CREATE TABLE u (id INTEGER)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b'), (3, 'c')");
            db.ExecuteSQL("INSERT INTO u (id) VALUES (2), (3)");
            db.ExecuteSQL("DELETE FROM t USING u WHERE t.id = u.id");
            Assert.Equal(["1|a"], db.ExecuteQuery("SELECT id, name FROM t ORDER BY id")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresOrderBy_NullPlacementDefaultsMatchPostgres(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, v INTEGER)");
            db.ExecuteSQL("INSERT INTO t (id, v) VALUES (1, 2), (2, NULL), (3, 1)");
            Assert.Equal(["3", "1", "2"], db.ExecuteQuery("SELECT id FROM t ORDER BY v")
                .Select(static r => Text(r["id"])));
            Assert.Equal(["2", "1", "3"], db.ExecuteQuery("SELECT id FROM t ORDER BY v DESC")
                .Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresLike_IsCaseSensitive(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'Abc'), (2, 'abc'), (3, 'xyz')");
            Assert.Equal(["2|abc"], db.ExecuteQuery("SELECT id, name FROM t WHERE name LIKE 'a%' ORDER BY id")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresILike_IsCaseInsensitive_AndErrorWordingMatchesPostgres(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'Abc'), (2, 'abc'), (3, 'xyz')");
            Assert.Equal(["1|Abc", "2|abc"], db.ExecuteQuery("SELECT id, name FROM t WHERE name ILIKE 'a%' ORDER BY id")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
            var missingTable = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT * FROM missing_table"));
            Assert.Contains("relation \"missing_table\" does not exist", missingTable.Message);
            var missingColumn = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT nope FROM t"));
            Assert.Contains("column \"nope\" does not exist", missingColumn.Message);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresSequences_NextvalCurrvalSetvalAndLastval(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE s START WITH 5 INCREMENT BY 2");
            var first = db.ExecuteQuery("SELECT nextval('s') AS n, currval('s') AS c, lastval() AS l").Single();
            Assert.Equal("5|5|5", $"{Text(first["n"])}|{Text(first["c"])}|{Text(first["l"])}");
            Assert.Equal("7", Text(db.ExecuteQuery("SELECT nextval('s') AS n").Single()["n"]));
            Assert.Equal("100", Text(db.ExecuteQuery("SELECT setval('s', 100, false) AS s").Single()["s"]));
            Assert.Equal("100", Text(db.ExecuteQuery("SELECT nextval('s') AS n").Single()["n"]));
            Assert.Equal("102", Text(db.ExecuteQuery("SELECT nextval('s') AS n").Single()["n"]));
            db.ExecuteSQL("DROP SEQUENCE s");
            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT nextval('s') AS n"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
