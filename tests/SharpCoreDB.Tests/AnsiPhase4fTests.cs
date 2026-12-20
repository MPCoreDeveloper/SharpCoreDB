// <copyright file="AnsiPhase4fTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 4f: sequence objects — <c>CREATE SEQUENCE [START WITH n] [INCREMENT BY n]</c>,
/// <c>DROP SEQUENCE</c> and <c>NEXT VALUE FOR name</c> — on both storages, including persistence across a reopen.
/// </summary>
public sealed class AnsiPhase4fTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase4fTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4f_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase4f_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private const string CreateTable = "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)";

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        (
            [
                "CREATE SEQUENCE s",
                CreateTable,
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 10)",
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 20)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|10", "2|20"]),
        (
            [
                "CREATE SEQUENCE s START WITH 10 INCREMENT BY 5",
                CreateTable,
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 1)",
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 2)",
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 3)",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["10|1", "15|2", "20|3"]),
        (
            [
                "CREATE SEQUENCE s AS INTEGER START WITH 3",
                CreateTable,
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 1)",
            ],
            "SELECT id FROM t",
            ["3"]),
        (
            [
                "CREATE SEQUENCE s",
                "SELECT NEXT VALUE FOR s AS n",
                "SELECT NEXT VALUE FOR s AS n",
            ],
            "SELECT NEXT VALUE FOR s AS n",
            ["3"]),
        (
            [
                "CREATE SEQUENCE s",
                CreateTable,
                "INSERT INTO t (id, v) VALUES (1, 1)",
                "INSERT INTO t (id, v) VALUES (2, 2)",
            ],
            "SELECT NEXT VALUE FOR s AS n FROM t ORDER BY id",
            ["1", "2"]),
        (
            [
                "CREATE SEQUENCE IF NOT EXISTS s",
                "CREATE SEQUENCE IF NOT EXISTS s",
                CreateTable,
                "INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 1)",
                "DROP SEQUENCE s",
                "DROP SEQUENCE IF EXISTS s",
            ],
            "SELECT id FROM t",
            ["1"]),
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
    public void ExecuteQuery_Sequences_AnswersAsExpected(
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
    public void Sequences_CurrentValuePersistsAcrossReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE s START WITH 5 INCREMENT BY 2");
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 1)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            reopened.ExecuteSQL("INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 2)");

            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(["5|1", "7|2"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sequences_InvalidOperations_Throw(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("CREATE SEQUENCE s");

            var duplicate = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE SEQUENCE s"));
            Assert.Contains("already exists", duplicate.Message, StringComparison.Ordinal);
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DROP SEQUENCE missing"));

            db.ExecuteSQL("DROP SEQUENCE s");
            Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("INSERT INTO t (id, v) VALUES (NEXT VALUE FOR s, 1)"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE SEQUENCE s INCREMENT BY 0"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
