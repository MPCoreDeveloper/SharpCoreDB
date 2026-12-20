// <copyright file="AnsiPhase4bTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4b: view column lists and <c>WITH [LOCAL|CASCADED] CHECK OPTION</c>, including persistence.
/// Runs on directory and single-file storage.
/// </summary>
public sealed class AnsiPhase4bTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4bTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4b_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4b_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE vw_base (id INTEGER PRIMARY KEY, pos INTEGER, name TEXT)",
        "INSERT INTO vw_base VALUES (1, 5, 'a')",
        "INSERT INTO vw_base VALUES (2, -1, 'b')",
        "INSERT INTO vw_base VALUES (3, 7, 'c')",
    ];

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        (
            [.. Fixture, "CREATE VIEW v (x, y) AS SELECT id, name FROM vw_base"],
            "SELECT x, y FROM v ORDER BY x",
            ["1|a", "2|b", "3|c"]),
        (
            [.. Fixture, "CREATE VIEW v (id2, label) AS SELECT id, name || '!' FROM vw_base WHERE pos > 0"],
            "SELECT id2, label FROM v ORDER BY id2",
            ["1|a!", "3|c!"]),
        (
            [.. Fixture, "CREATE VIEW v (a, b, c) AS SELECT * FROM vw_base"],
            "SELECT a, b, c FROM v ORDER BY a",
            ["1|5|a", "2|-1|b", "3|7|c"]),
        (
            [.. Fixture, "CREATE VIEW vw_pos AS SELECT id, pos FROM vw_base WHERE pos > 0 WITH CHECK OPTION"],
            "SELECT id, pos FROM vw_pos ORDER BY id",
            ["1|5", "3|7"]),
        (
            [.. Fixture, "CREATE VIEW vw_local AS SELECT id FROM vw_base WHERE pos > 0 WITH LOCAL CHECK OPTION"],
            "SELECT id FROM vw_local ORDER BY id",
            ["1", "3"]),
        (
            [.. Fixture, "CREATE VIEW vw_cascade AS SELECT id FROM vw_base WHERE pos > 0 WITH CASCADED CHECK OPTION"],
            "SELECT id FROM vw_cascade ORDER BY id",
            ["1", "3"]),
        (
            [.. Fixture, "CREATE VIEW v (ident, amount) AS SELECT id, pos FROM vw_base WHERE pos > 0 WITH CHECK OPTION"],
            "SELECT ident, amount FROM v ORDER BY ident",
            ["1|5", "3|7"]),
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
    public void ExecuteQuery_ViewColumnListAndCheckOption_AnswersAsExpected(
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
    public void CreateView_WithColumnListAndCheckOption_PersistsAcrossReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            foreach (var stmt in Fixture)
            {
                db.ExecuteSQL(stmt);
            }

            db.ExecuteSQL("CREATE VIEW v (x, y) AS SELECT id, name FROM vw_base");
            db.ExecuteSQL("CREATE VIEW vw_pos AS SELECT id, pos FROM vw_base WHERE pos > 0 WITH CHECK OPTION");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            var rows = reopened.ExecuteQuery("SELECT x, y FROM v ORDER BY x");
            Assert.Equal(["1|a", "2|b", "3|c"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
            var posRows = reopened.ExecuteQuery("SELECT id, pos FROM vw_pos ORDER BY id");
            Assert.Equal(["1|5", "3|7"], posRows.Select(static row => string.Join("|", row.Values.Select(Text))));

            var view = ((IMetadataProvider)reopened).GetViews().Single(v => v.Name == "v");
            Assert.Equal(["x", "y"], view.Columns.Select(static column => column.Name));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
