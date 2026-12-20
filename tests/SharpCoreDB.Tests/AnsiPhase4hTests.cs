// <copyright file="AnsiPhase4hTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4h: <c>MERGE INTO … USING … ON … WHEN [NOT] MATCHED THEN …</c> (issue #789, item D7) on both storage
/// layouts — table and subquery sources, matched UPDATE / DELETE and not-matched INSERT, with a WHEN condition.
/// </summary>
public sealed class AnsiPhase4hTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4hTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4h_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4h_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private const string TargetSetup =
        "CREATE TABLE t (id INTEGER PRIMARY KEY, val TEXT, n INTEGER)";

    private const string SourceSetup =
        "CREATE TABLE src (id INTEGER, val TEXT, n INTEGER)";

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        // Table source with an alias: matched row updated, missing row inserted.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'old', 10)",
                "INSERT INTO t (id, val, n) VALUES (3, 'keep', 30)",
                "INSERT INTO src (id, val, n) VALUES (1, 'new', 1)",
                "INSERT INTO src (id, val, n) VALUES (2, 'added', 2)",
                "MERGE INTO t USING src s ON t.id = s.id " +
                "WHEN MATCHED THEN UPDATE SET val = s.val, n = s.n " +
                "WHEN NOT MATCHED THEN INSERT (id, val, n) VALUES (s.id, s.val, s.n)",
            ],
            "SELECT id, val, n FROM t ORDER BY id",
            ["1|new|1", "2|added|2", "3|keep|30"]),
        // Subquery source, as the issue's reproduction spells it.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'old', 10)",
                "INSERT INTO src (id, val, n) VALUES (1, 'sub', 5)",
                "INSERT INTO src (id, val, n) VALUES (4, 'fresh', 4)",
                "MERGE INTO t USING (SELECT id, val, n FROM src) s ON t.id = s.id " +
                "WHEN MATCHED THEN UPDATE SET val = s.val " +
                "WHEN NOT MATCHED THEN INSERT (id, val, n) VALUES (s.id, s.val, s.n)",
            ],
            "SELECT id, val, n FROM t ORDER BY id",
            ["1|sub|10", "4|fresh|4"]),
        // The SET expression reads both sides: the qualified target column and the source column.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'base', 10)",
                "INSERT INTO src (id, val, n) VALUES (1, '+more', 5)",
                "MERGE INTO t USING src AS s ON t.id = s.id " +
                "WHEN MATCHED THEN UPDATE SET n = t.n + s.n, val = t.val || s.val",
            ],
            "SELECT id, val, n FROM t",
            ["1|base+more|15"]),
        // WHEN MATCHED AND: only the rows whose condition holds are updated.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'small', 10)",
                "INSERT INTO t (id, val, n) VALUES (2, 'big', 20)",
                "INSERT INTO src (id, val, n) VALUES (1, 'hit', 1)",
                "INSERT INTO src (id, val, n) VALUES (2, 'miss', 2)",
                "MERGE INTO t USING src s ON t.id = s.id " +
                "WHEN MATCHED AND s.n = 1 THEN UPDATE SET val = s.val",
            ],
            "SELECT id, val FROM t ORDER BY id",
            ["1|hit", "2|big"]),
        // WHEN NOT MATCHED AND: the condition decides whether a missing row is inserted.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'present', 10)",
                "INSERT INTO src (id, val, n) VALUES (1, 'x', 1)",
                "INSERT INTO src (id, val, n) VALUES (2, 'wanted', 2)",
                "INSERT INTO src (id, val, n) VALUES (3, 'skip', 3)",
                "MERGE INTO t USING src s ON t.id = s.id " +
                "WHEN NOT MATCHED AND s.val <> 'skip' THEN INSERT (id, val, n) VALUES (s.id, s.val, s.n)",
            ],
            "SELECT id, val FROM t ORDER BY id",
            ["1|present", "2|wanted"]),
        // WHEN MATCHED THEN DELETE removes the matched targets and leaves the rest alone.
        (
            [
                TargetSetup,
                SourceSetup,
                "INSERT INTO t (id, val, n) VALUES (1, 'gone', 10)",
                "INSERT INTO t (id, val, n) VALUES (2, 'stays', 20)",
                "INSERT INTO src (id, val, n) VALUES (1, 'gone', 0)",
                "MERGE INTO t USING src s ON t.id = s.id WHEN MATCHED THEN DELETE",
            ],
            "SELECT id, val FROM t ORDER BY id",
            ["2|stays"]),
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
    public void ExecuteMerge_AnswersAsExpected(string[] statements, string query, string[] expected, bool singleFile)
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
