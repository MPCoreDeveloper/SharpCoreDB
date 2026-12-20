// <copyright file="AnsiPhase4gTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4g: computed generated columns — <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c> — on both
/// storages: the value is computed on INSERT and recomputed on UPDATE, and the expression persists across a reopen.
/// </summary>
public sealed class AnsiPhase4gTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4gTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4g_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4g_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        (
            [
                "CREATE TABLE t (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 2) STORED)",
                "INSERT INTO t (a) VALUES (21)",
            ],
            "SELECT a, b FROM t ORDER BY a",
            ["21|42"]),
        (
            [
                "CREATE TABLE t (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 2) VIRTUAL)",
                "INSERT INTO t (a) VALUES (21)",
            ],
            "SELECT a, b FROM t ORDER BY a",
            ["21|42"]),
        (
            [
                "CREATE TABLE t (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 2) STORED)",
                "INSERT INTO t (a) VALUES (21)",
                "UPDATE t SET a = 10 WHERE a = 21",
            ],
            "SELECT a, b FROM t ORDER BY a",
            ["10|20"]),
        (
            [
                "CREATE TABLE t (first TEXT, last TEXT, full TEXT GENERATED ALWAYS AS (first || ' ' || last) STORED)",
                "INSERT INTO t (first, last) VALUES ('Ada', 'Lovelace')",
            ],
            "SELECT first, full FROM t",
            ["Ada|Ada Lovelace"]),
        (
            [
                "CREATE TABLE t (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 2) STORED)",
                "INSERT INTO t (a) VALUES (1)",
                "INSERT INTO t (a) VALUES (2)",
                "INSERT INTO t (a) VALUES (3)",
            ],
            "SELECT SUM(b) AS total FROM t",
            ["12"]),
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
    public void ExecuteQuery_ComputedColumns_AnswersAsExpected(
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
    public void ComputedColumns_ExpressionAndValuesSurviveReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 3) STORED)");
            db.ExecuteSQL("INSERT INTO t (a) VALUES (7)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            reopened.ExecuteSQL("INSERT INTO t (a) VALUES (4)");

            var rows = reopened.ExecuteQuery("SELECT a, b FROM t ORDER BY a");
            Assert.Equal(["4|12", "7|21"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
