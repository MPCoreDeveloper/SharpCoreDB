// <copyright file="PostgresProfileTests.cs" company="MPCoreDeveloper">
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

/// <summary>Phase 3 PostgreSQL profile first slice: opening, casts, SERIAL, scalar functions and rowid refusal.</summary>
public sealed class PostgresProfileTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Postgres_{Guid.NewGuid():N}");

    public PostgresProfileTests()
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

    private string PathFor(bool singleFile) => Path.Combine(_root, singleFile ? "pg.scdb" : "pgdir");

    private IDatabase Open(bool singleFile) =>
        _factory.Create(PathFor(singleFile), "pw", config: new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres });

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_OpensAndKeepsInt32Integer(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.Equal(DataType.Integer, table.ColumnTypes[table.Columns.IndexOf("id")]);
            Assert.Equal(["1|a", "2|b"], db.ExecuteQuery("SELECT id, name FROM t ORDER BY id")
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
    public void PostgresCastOperator_RewritesToCast(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (7, 'x')");
            Assert.Equal(["42", "2", "7"], db.ExecuteQuery("SELECT '42'::int AS a, 2::text AS b, id::text AS c FROM t")
                .Single().Values.Select(Text));
            Assert.Equal(["7|x"], db.ExecuteQuery("SELECT id, name FROM t WHERE id::text = '7'")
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
    public void PostgresSerial_GeneratesSequentialIds(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE items (id SERIAL PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO items (name) VALUES ('a'), ('b')");
            Assert.Equal(["1|a", "2|b"], db.ExecuteQuery("SELECT id, name FROM items ORDER BY id")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
            db.ExecuteSQL("INSERT INTO items (name) VALUES ('c')");
            Assert.Equal(["1", "2", "3"], db.ExecuteQuery("SELECT id FROM items ORDER BY id")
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
    public void PostgresScalarFunctions_HandleUuidNowToCharAndLastval(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE items (id SERIAL PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO items (name) VALUES ('a')");
            var row = db.ExecuteQuery(
                "SELECT gen_random_uuid() AS u, NOW() AS n, " +
                "to_char('2026-12-21 10:20:30', 'YYYY-MM-DD HH24:MI:SS') AS f, lastval() AS l").Single();
            Assert.Equal(36, Text(row["u"]).Length);
            Assert.True(Guid.TryParse(Text(row["u"]), out _));
            Assert.False(string.IsNullOrWhiteSpace(Text(row["n"])));
            Assert.Equal("2026-12-21 10:20:30", Text(row["f"]));
            Assert.Equal("1", Text(row["l"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_RefusesSqliteRowIdNames(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER)");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (1)");
            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT rowid FROM t"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT oid FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
