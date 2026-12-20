// <copyright file="AnsiPhase4aTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4a: <c>CREATE TABLE … AS SELECT</c> (CTAS), <c>TRUNCATE TABLE</c>, <c>INSERT … DEFAULT VALUES</c>
/// and named table constraints on both storages.
/// </summary>
public sealed class AnsiPhase4aTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4aTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4a_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4a_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] SourceFixture =
    [
        "CREATE TABLE src (id INTEGER PRIMARY KEY, name TEXT, n INTEGER, flag INTEGER)",
        "INSERT INTO src VALUES (1, 'a', 2, 0)",
        "INSERT INTO src VALUES (2, 'b', 3, 0)",
        "INSERT INTO src VALUES (3, 'c', 4, 1)",
    ];

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        (
            [.. SourceFixture, "CREATE TABLE ca AS SELECT id, name, n * 2 AS dbl FROM src"],
            "SELECT id, name, dbl FROM ca ORDER BY id",
            ["1|a|4", "2|b|6", "3|c|8"]),
        (
            [.. SourceFixture, "CREATE TABLE totals AS SELECT flag, COUNT(*) AS c, SUM(n) AS total FROM src GROUP BY flag"],
            "SELECT flag, c, total FROM totals ORDER BY flag",
            ["0|2|5", "1|1|4"]),
        (
            [.. SourceFixture, "CREATE TABLE ca_empty AS SELECT id, name FROM src WHERE id > 100"],
            "SELECT id, name FROM ca_empty",
            []),
        (
            [.. SourceFixture, "TRUNCATE TABLE src"],
            "SELECT COUNT(*) AS c FROM src",
            ["0"]),
        (
            [.. SourceFixture, "TRUNCATE TABLE src", "INSERT INTO src VALUES (9, 'z', 90, 1)"],
            "SELECT id, name, n FROM src",
            ["9|z|90"]),
        (
            [
                "CREATE TABLE defaults_t (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT DEFAULT 'x', n INTEGER DEFAULT 5)",
                "INSERT INTO defaults_t DEFAULT VALUES",
            ],
            "SELECT id, name, n FROM defaults_t",
            ["1|x|5"]),
        (
            [
                "CREATE TABLE nc (id INTEGER, a INTEGER, CONSTRAINT nc_pk PRIMARY KEY (id), CONSTRAINT nc_chk CHECK (a > 0))",
                "INSERT INTO nc VALUES (1, 5)",
            ],
            "SELECT id, a FROM nc",
            ["1|5"]),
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
    public void ExecuteQuery_DdlAndDmlCore_AnswersAsExpected(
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
