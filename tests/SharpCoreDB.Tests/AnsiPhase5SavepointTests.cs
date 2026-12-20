// <copyright file="AnsiPhase5SavepointTests.cs" company="MPCoreDeveloper">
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
/// ANSI SQL Phase 5 — savepoints (issue #789, item E2): <c>SAVEPOINT</c>, <c>RELEASE SAVEPOINT</c> and
/// <c>ROLLBACK TO SAVEPOINT</c> inside an active transaction on both storage layouts: a savepoint restores the rows of
/// every table to their state at definition, release keeps the work, and same-name savepoints shadow each other.
/// </summary>
public sealed class AnsiPhase5SavepointTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase5SavepointTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase5Sp_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase5Sp_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private const string Table = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)";

    private static readonly (string[] Statements, string Query, string[] Rows)[] Cases =
    [
        // ROLLBACK TO SAVEPOINT discards the inserts made after the savepoint and keeps the earlier ones.
        (
            [
                Table,
                "BEGIN",
                "INSERT INTO t (id, v) VALUES (1, 'a')",
                "SAVEPOINT sp1",
                "INSERT INTO t (id, v) VALUES (2, 'b')",
                "ROLLBACK TO SAVEPOINT sp1",
                "COMMIT",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|a"]),
        // RELEASE SAVEPOINT keeps the work done after the savepoint.
        (
            [
                Table,
                "BEGIN",
                "INSERT INTO t (id, v) VALUES (1, 'a')",
                "SAVEPOINT sp1",
                "INSERT INTO t (id, v) VALUES (2, 'b')",
                "RELEASE SAVEPOINT sp1",
                "COMMIT",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|a", "2|b"]),
        // Rolling back to an outer savepoint also discards the savepoints defined after it.
        (
            [
                Table,
                "BEGIN",
                "INSERT INTO t (id, v) VALUES (1, 'r1')",
                "SAVEPOINT s1",
                "INSERT INTO t (id, v) VALUES (2, 'r2')",
                "SAVEPOINT s2",
                "INSERT INTO t (id, v) VALUES (3, 'r3')",
                "ROLLBACK TO SAVEPOINT s1",
                "COMMIT",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|r1"]),
        // Same-name savepoints shadow each other: rolling back reaches the most recent definition.
        (
            [
                Table,
                "BEGIN",
                "SAVEPOINT sp",
                "INSERT INTO t (id, v) VALUES (1, 'first')",
                "SAVEPOINT sp",
                "INSERT INTO t (id, v) VALUES (2, 'second')",
                "ROLLBACK TO SAVEPOINT sp",
                "COMMIT",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|first"]),
        // UPDATE rollback: the row returns to its pre-savepoint value.
        (
            [
                Table,
                "INSERT INTO t (id, v) VALUES (1, 'a')",
                "BEGIN",
                "UPDATE t SET v = 'b' WHERE id = 1",
                "SAVEPOINT sp",
                "UPDATE t SET v = 'c' WHERE id = 1",
                "ROLLBACK TO SAVEPOINT sp",
                "COMMIT",
            ],
            "SELECT id, v FROM t",
            ["1|b"]),
        // DELETE rollback: a deleted row comes back with its values.
        (
            [
                Table,
                "INSERT INTO t (id, v) VALUES (1, 'a')",
                "INSERT INTO t (id, v) VALUES (2, 'b')",
                "BEGIN",
                "DELETE FROM t WHERE id = 2",
                "SAVEPOINT sp",
                "DELETE FROM t WHERE id = 1",
                "ROLLBACK TO SAVEPOINT sp",
                "COMMIT",
            ],
            "SELECT id, v FROM t ORDER BY id",
            ["1|a"]),
        // A table without a declared primary key (hidden rowid) restores too.
        (
            [
                "CREATE TABLE t (v TEXT)",
                "BEGIN",
                "INSERT INTO t (v) VALUES ('kept')",
                "SAVEPOINT sp",
                "INSERT INTO t (v) VALUES ('dropped')",
                "ROLLBACK TO SAVEPOINT sp",
                "COMMIT",
            ],
            "SELECT v FROM t ORDER BY v",
            ["kept"]),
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
    public void Savepoint_Behaviour_MatchesTheStandard(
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
    public void Savepoint_OutsideTransaction_IsRejected(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(Table);
            var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("SAVEPOINT sp1"));
            Assert.Contains("SAVEPOINT", error.Message, StringComparison.Ordinal);

            db.ExecuteSQL("BEGIN");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("RELEASE SAVEPOINT nope"));
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ROLLBACK TO SAVEPOINT nope"));
            db.ExecuteSQL("ROLLBACK");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
