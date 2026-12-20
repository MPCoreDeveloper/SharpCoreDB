// <copyright file="AnsiPhase4iTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// ANSI SQL Phase 4i: schemas — <c>CREATE SCHEMA</c>, <c>DROP SCHEMA [CASCADE|RESTRICT]</c> and schema-qualified
/// table names (<c>s1.x</c>) across CREATE/INSERT/SELECT/UPDATE/DELETE/DROP TABLE, on both storage layouts
/// (issue #789, item D11).
/// </summary>
public sealed class AnsiPhase4iTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4iTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4i_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4i_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        // Schema-qualified CRUD: CREATE TABLE, INSERT, UPDATE, DELETE and SELECT on s1.t.
        (
            [
                "CREATE SCHEMA s1",
                "CREATE TABLE s1.t (id INTEGER PRIMARY KEY, v TEXT)",
                "INSERT INTO s1.t (id, v) VALUES (1, 'a')",
                "INSERT INTO s1.t (id, v) VALUES (2, 'b')",
                "UPDATE s1.t SET v = 'B' WHERE id = 1",
                "DELETE FROM s1.t WHERE id = 2",
            ],
            "SELECT id, v FROM s1.t ORDER BY id",
            ["1|B"]),
        // A schema-qualified table and a plain table coexist without shadowing each other.
        (
            [
                "CREATE SCHEMA s1",
                "CREATE TABLE s1.t (id INTEGER PRIMARY KEY, v TEXT)",
                "CREATE TABLE plain (id INTEGER PRIMARY KEY, v TEXT)",
                "INSERT INTO s1.t (id, v) VALUES (1, 'schema')",
                "INSERT INTO plain (id, v) VALUES (1, 'plain')",
            ],
            "SELECT v FROM plain ORDER BY v",
            ["plain"]),
        // DROP SCHEMA CASCADE removes the schema and its table; information_schema lists the created schema.
        (
            [
                "CREATE SCHEMA s1",
                "CREATE SCHEMA s2",
                "CREATE TABLE s2.t (id INTEGER)",
                "DROP SCHEMA s2 CASCADE",
            ],
            "SELECT schema_name FROM information_schema.schemata ORDER BY schema_name",
            ["information_schema", "pg_catalog", "public", "s1"]),
    ];

    public static TheoryData<string[], string, string[], bool> CasesOnBothStorages
    {
        get
        {
            var data = new TheoryData<string[], string, string[], bool>();
            foreach (bool singleFile in (bool[])[false, true])
            {
                foreach (var (statements, query, rows) in Cases)
                {
                    data.Add(statements, query, rows, singleFile);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(CasesOnBothStorages))]
    public void ExecuteSchemaStatements_AnswersAsExpected(
        string[] statements, string query, string[] expected, bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            foreach (var stmt in statements)
            {
                db.ExecuteSQL(stmt);
            }

            var rows = db.ExecuteQuery(query);

            Assert.Equal(expected, rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemasAndQualifiedTables_SurviveReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE SCHEMA s1");
            db.ExecuteSQL("CREATE TABLE s1.t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO s1.t (id, v) VALUES (1, 'first')");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            reopened.ExecuteSQL("INSERT INTO s1.t (id, v) VALUES (2, 'second')");

            var rows = reopened.ExecuteQuery("SELECT id, v FROM s1.t ORDER BY id");
            Assert.Equal(["1|first", "2|second"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));

            var schemas = reopened.ExecuteQuery("SELECT schema_name FROM information_schema.schemata ORDER BY schema_name");
            Assert.Contains(schemas, static row => string.Equals(row["schema_name"]?.ToString(), "s1", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemaErrors_AreReported(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE SCHEMA s1");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("CREATE SCHEMA s1"));
            db.ExecuteSQL("CREATE SCHEMA IF NOT EXISTS s1");
            db.ExecuteSQL("DROP SCHEMA IF EXISTS nope");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP SCHEMA nope"));
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP SCHEMA public"));

            db.ExecuteSQL("CREATE TABLE s1.t (id INTEGER)");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP SCHEMA s1"));

            db.ExecuteSQL("DROP SCHEMA s1 CASCADE");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteQuery("SELECT * FROM s1.t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
