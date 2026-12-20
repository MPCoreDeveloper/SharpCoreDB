// <copyright file="AnsiPhase4jTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4j: foreign-key enforcement — orphan INSERT rejection and referential actions
/// (<c>ON DELETE CASCADE</c> / <c>RESTRICT</c> / <c>SET NULL</c>, <c>ON UPDATE CASCADE</c>) on both storage layouts
/// (issue #789, item D1).
/// </summary>
public sealed class AnsiPhase4jTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4jTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4j_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4j_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForeignKey_OrphanInsert_IsRejected(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id))");
            db.ExecuteSQL("INSERT INTO p (id, name) VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (10, 1)");
            db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (12, NULL)");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (11, 99)"));

            var rows = db.ExecuteQuery("SELECT id, pid FROM c ORDER BY id");
            Assert.Equal(["10|1", "12|NULL"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForeignKey_DeleteRestrict_RejectsParentDelete(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE p (id INTEGER PRIMARY KEY)");
            db.ExecuteSQL("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE RESTRICT)");
            db.ExecuteSQL("INSERT INTO p (id) VALUES (1)");
            db.ExecuteSQL("INSERT INTO c (id, pid) VALUES (10, 1)");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DELETE FROM p WHERE id = 1"));

            var parents = db.ExecuteQuery("SELECT COUNT(*) AS n FROM p");
            var children = db.ExecuteQuery("SELECT COUNT(*) AS n FROM c");
            Assert.Equal("1", Text(parents[0].Values.First()));
            Assert.Equal("1", Text(children[0].Values.First()));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        // ON DELETE CASCADE removes the child rows of a deleted parent and leaves the other parent's rows.
        (
            [
                "CREATE TABLE p (id INTEGER PRIMARY KEY)",
                "CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE CASCADE)",
                "INSERT INTO p (id) VALUES (1)",
                "INSERT INTO p (id) VALUES (2)",
                "INSERT INTO c (id, pid) VALUES (10, 1)",
                "INSERT INTO c (id, pid) VALUES (11, 1)",
                "INSERT INTO c (id, pid) VALUES (12, 2)",
                "DELETE FROM p WHERE id = 1",
            ],
            "SELECT id, pid FROM c ORDER BY id",
            ["12|2"]),
        // ON DELETE SET NULL clears the child's reference and keeps the row.
        (
            [
                "CREATE TABLE p (id INTEGER PRIMARY KEY)",
                "CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE SET NULL)",
                "INSERT INTO p (id) VALUES (1)",
                "INSERT INTO c (id, pid) VALUES (10, 1)",
                "DELETE FROM p WHERE id = 1",
            ],
            "SELECT id, pid FROM c ORDER BY id",
            ["10|NULL"]),
        // ON UPDATE CASCADE follows a changed parent key in the child rows.
        (
            [
                "CREATE TABLE p (id INTEGER PRIMARY KEY)",
                "CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON UPDATE CASCADE)",
                "INSERT INTO p (id) VALUES (1)",
                "INSERT INTO c (id, pid) VALUES (10, 1)",
                "UPDATE p SET id = 5 WHERE id = 1",
            ],
            "SELECT id, pid FROM c ORDER BY id",
            ["10|5"]),
        // DEFERRABLE INITIALLY DEFERRED is accepted on a valid child row.
        (
            [
                "CREATE TABLE p (id INTEGER PRIMARY KEY)",
                "CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p(id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED)",
                "INSERT INTO p (id) VALUES (1)",
                "INSERT INTO c (id, pid) VALUES (10, 1)",
            ],
            "SELECT id, pid FROM c",
            ["10|1"]),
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
    public void ForeignKey_ReferentialActions_BehaveAsExpected(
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

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}

