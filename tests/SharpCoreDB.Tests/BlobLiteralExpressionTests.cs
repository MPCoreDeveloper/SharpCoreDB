// <copyright file="BlobLiteralExpressionTests.cs" company="MPCoreDeveloper">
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

/// <summary>
/// A blob literal, <c>X'0A0B'</c>, is a blob in an expression, as in SQLite. The scalar evaluator did not read it:
/// <c>SELECT length(X'0102')</c> returned its own text, <c>SELECT length(X'0102') FROM t</c> returned the row, and
/// <c>WHERE b = X'0102'</c> compared the column with the text X'0102', so it matched no row and <c>&lt;&gt;</c> matched
/// every one. A malformed literal is refused with SQLite's "unrecognized token". Each expected result is SQLite 3.53's,
/// on both storages.
/// </summary>
public sealed class BlobLiteralExpressionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public BlobLiteralExpressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_BlobLiteralExpressionTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_BlobLiteralExpressionTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private sealed record Script(string[] Statements, string Query, string[] Expected);

    private static readonly Script[] Scripts =
    [
        new(
            [],
            "SELECT length(X'0102')",
            ["2"]),
        new(
            [],
            "SELECT typeof(X'00')",
            ["blob"]),
        new(
            [],
            "SELECT quote(X'0aff')",
            ["X'0AFF'"]),
        new(
            [],
            "SELECT length(X'')",
            ["0"]),
        new(
            [],
            "SELECT X'41' = X'41'",
            ["1"]),
        new(
            [],
            "SELECT X'41' = 'A'",
            ["0"]),
        new(
            [],
            "SELECT X'41' || 'B'",
            ["AB"]),
        new(
            [],
            "SELECT CAST(X'414243' AS TEXT)",
            ["ABC"]),
        new(
            [],
            "SELECT upper(X'616263')",
            ["ABC"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT length(X'0102') FROM t WHERE a = 1",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT quote(X'0102') FROM t WHERE a = 1",
            ["X'0102'"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT typeof(X'01') FROM t WHERE a = 1",
            ["blob"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b = X'0102'",
            ["1"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b <> X'0102' ORDER BY a",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b IN (X'FF', X'0102') ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "INSERT INTO t VALUES (4, 'z', X'ABCD')",
            ],
            "SELECT quote(b) FROM t WHERE a = 4",
            ["X'ABCD'"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "UPDATE t SET b = X'00' WHERE a = 3",
            ],
            "SELECT quote(b) FROM t WHERE a = 3",
            ["X'00'"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
                "DELETE FROM t WHERE b = X'FF'",
            ],
            "SELECT a FROM t ORDER BY a",
            ["1", "3"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE X'FF' = b",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a, length(X'0102') FROM t ORDER BY a",
            ["1|2", "2|2", "3|2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT typeof(X'0102') AS k FROM t WHERE a = 2",
            ["blob"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b = X'0102' OR b = X'ff' ORDER BY a",
            ["1", "2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b IS X'FF'",
            ["2"]),
        new(
            [
                "CREATE TABLE t(a INTEGER, s TEXT, b BLOB)",
                "INSERT INTO t VALUES (1, 'x', X'0102')",
                "INSERT INTO t VALUES (2, 'y', X'FF')",
                "INSERT INTO t VALUES (3, NULL, NULL)",
            ],
            "SELECT a FROM t WHERE b > X'01' ORDER BY a",
            ["1", "2"]),
    ];

    public static TheoryData<int, bool> Cases()
    {
        var data = new TheoryData<int, bool>();
        for (int i = 0; i < Scripts.Length; i++)
        {
            data.Add(i, false);
            data.Add(i, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ExecuteQuery_BlobLiteral_AnswersAsSqlite(int index, bool singleFile)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(script.Expected, Rows(db, script.Query));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT X'0102' AS v", false)]
    [InlineData("SELECT X'0102' AS v", true)]
    [InlineData("SELECT x'0102' AS v", false)]
    public void ExecuteQuery_BlobLiteral_IsABlob(string sql, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Equal(new byte[] { 1, 2 }, Assert.IsType<byte[]>(db.ExecuteQuery(sql).Single()["v"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE X'0G' = b", false)]
    [InlineData("SELECT a FROM t WHERE X'0G' = b", true)]
    [InlineData("SELECT a FROM t WHERE b = X'012'", false)]
    [InlineData("SELECT a FROM t WHERE b = X'012'", true)]
    public void ExecuteQuery_MalformedBlobLiteral_IsRefusedAsSqlite(string sql, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (a INTEGER, b BLOB)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, X'01')");

            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery(sql));
            Assert.Contains("unrecognized token", error.GetBaseException().Message, StringComparison.Ordinal);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static IEnumerable<string> Rows(IDatabase db, string sql) =>
        db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)));

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
