// <copyright file="DoubleQuotedNameTests.cs" company="MPCoreDeveloper">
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
/// SQLite reads a double-quoted name as a column when the statement has one by that name, and otherwise as a string
/// literal: <c>WHERE "xs" = 'xs'</c> is true for every row and <c>SELECT "xs" FROM t</c> answers 'xs'. The
/// single-table evaluators read every double-quoted word as a column, so such a WHERE matched no row (or was refused
/// as "no such column"), an UPDATE or DELETE with one changed nothing and the select item answered NULL. A qualified
/// name (<c>t."xs"</c>) is still a column and still refused. Each expected result or message is SQLite 3.53's, on both
/// storages.
/// </summary>
public sealed class DoubleQuotedNameTests : IDisposable
{
    private static readonly string[] TOnly =
    [
        "CREATE TABLE t(a INTEGER, s TEXT)",
        "INSERT INTO t VALUES (1, 'x')",
        "INSERT INTO t VALUES (2, 'xs')",
    ];

    private static readonly string[] TandU =
    [
        .. TOnly,
        "CREATE TABLE u(a INTEGER, b TEXT)",
        "INSERT INTO u VALUES (1, 'p')",
        "INSERT INTO u VALUES (2, 'xs')",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public DoubleQuotedNameTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_DoubleQuoted_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_DoubleQuoted_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the query under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" = 'xs'", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE s = \"xs\"", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"s\" = 'xs'", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" = 'zz'", [], null),
        new([.. TandU], "SELECT a FROM t WHERE a = 1 AND \"xs\" = 'xs'", ["1"], null),
        new([.. TandU], "SELECT a FROM t WHERE s IN (\"xs\", \"q\")", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE s LIKE \"x%\" ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE s BETWEEN \"a\" AND \"xa\"", ["1"], null),
        new([.. TandU], "SELECT a FROM t WHERE upper(\"xs\") = 'XS'", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" IS NOT NULL ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE t.\"xs\" = 1", null, "no such column: t.xs"),
        new([.. TandU], "SELECT a FROM t WHERE \"t\".\"xs\" = 1", null, "no such column: t.xs"),
        new([.. TandU], "SELECT a FROM t WHERE \"t\".\"a\" = 1", ["1"], null),
        new([.. TandU], "SELECT COUNT(*) FROM t WHERE \"xs\" = 'xs'", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" = s", ["2"], null),
        new([.. TandU], "SELECT \"xs\" FROM t ORDER BY a", ["xs", "xs"], null),
        new([.. TandU], "SELECT upper(\"xs\") FROM t ORDER BY a", ["XS", "XS"], null),
        new([.. TandU], "SELECT a FROM t ORDER BY \"xs\", a", ["1", "2"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE \"xs\" = 'xs' ORDER BY t.a", ["1", "2"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE u.b = \"xs\"", ["2"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.s = \"xs\" AND u.a = 1", ["2"], null),
        new([.. TandU], "WITH c AS (SELECT a FROM t) SELECT a FROM c WHERE \"xs\" = 'xs' ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM (SELECT a FROM t) WHERE \"xs\" = 'xs' ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM u WHERE \"xs\" = 'xs') ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE a IN (SELECT a FROM u WHERE b = \"xs\")", ["2"], null),
        new([.. TandU, "UPDATE t SET s = 'z' WHERE \"xs\" = 'xs'"], "SELECT a, s FROM t ORDER BY a", ["1|z", "2|z"], null),
        new([.. TandU, "UPDATE t SET s = 'z' WHERE s = \"xs\""], "SELECT a, s FROM t ORDER BY a", ["1|x", "2|z"], null),
        new([.. TandU, "UPDATE t SET s = \"q\" WHERE a = 1"], "SELECT a, s FROM t ORDER BY a", ["1|q", "2|xs"], null),
        new([.. TandU, "DELETE FROM t WHERE \"xs\" = 'xs'"], "SELECT a FROM t ORDER BY a", [], null),
        new([.. TandU, "DELETE FROM t WHERE s = \"xs\""], "SELECT a FROM t ORDER BY a", ["1"], null),
        new([.. TandU], "SELECT a FROM t GROUP BY a HAVING \"xs\" = 'xs' ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE CASE WHEN \"xs\" = 'xs' THEN 1 ELSE 0 END = 1 ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"a\" = 2", ["2"], null),
        new([.. TandU], "SELECT a AS \"k\" FROM t ORDER BY \"k\" DESC", ["2", "1"], null),
        new([.. TandU], "SELECT a AS k FROM t WHERE a > 0 ORDER BY \"k\" DESC", ["2", "1"], null),
        new([.. TandU], "SELECT \"a\" AS \"xs\" FROM t ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM \"t\" WHERE \"s\" = 'xs'", ["2"], null),
        new([.. TandU], "SELECT q.a FROM t AS \"q\" WHERE \"q\".a = 1", ["1"], null),
        new([.. TandU], "SELECT a FROM t q WHERE \"q\".\"s\" = \"xs\"", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE s = 'say \"xs\"' OR s = \"xs\"", ["2"], null),
        new([.. TandU, "INSERT INTO t VALUES (3, 'it''s')"], "SELECT a FROM t WHERE s = \"it's\"", ["3"], null),
        new([.. TandU], "SELECT \"xs\", a FROM t ORDER BY a", ["xs|1", "xs|2"], null),
        new([.. TandU], "SELECT COUNT(\"xs\") FROM t", ["2"], null),
        new([.. TandU], "SELECT MAX(\"xs\") FROM t", ["xs"], null),
        new([.. TandU], "SELECT a FROM t GROUP BY \"xs\"", ["1"], null),
        new([.. TandU], "SELECT \"s\" FROM t ORDER BY a", ["x", "xs"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"s\" LIKE 'x%' ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT a FROM t WHERE length(\"xs\") = 2 ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE \"b\" = 'p'", ["1"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.a = u.a WHERE \"zz\" = 'zz' ORDER BY t.a", ["1", "2"], null),
        new([.. TandU], "SELECT t.a FROM t JOIN u ON t.a = u.a AND \"zz\" = 'zz' ORDER BY t.a", ["1", "2"], null),
        new([.. TandU, "INSERT INTO t VALUES (3, \"q\")"], "SELECT a, s FROM t ORDER BY a", ["1|x", "2|xs", "3|q"], null),
        new([.. TandU, "INSERT INTO t (a, s) VALUES (3, \"q\")"], "SELECT a, s FROM t ORDER BY a", ["1|x", "2|xs", "3|q"], null),
        new([.. TandU, "UPDATE t SET s = upper(\"q\") WHERE a = 1"], "SELECT a, s FROM t ORDER BY a", ["1|Q", "2|xs"], null),
        new([.. TandU, "UPDATE t SET s = \"s\" || 'z' WHERE a = 1"], "SELECT a, s FROM t ORDER BY a", ["1|xz", "2|xs"], null),
        new([.. TandU, "DELETE FROM t WHERE \"s\" = \"xs\""], "SELECT a FROM t ORDER BY a", ["1"], null),
        new([.. TandU], "SELECT a FROM t WHERE a IN (SELECT a FROM u WHERE \"b\" = 'p')", ["1"], null),
        new([.. TandU], "SELECT a, (SELECT \"zz\" FROM u WHERE u.a = t.a) FROM t ORDER BY a", ["1|zz", "2|zz"], null),
        new([.. TandU], "SELECT DISTINCT \"xs\" FROM t", ["xs"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" = 'xs' LIMIT 1", ["1"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"xs\" = 'xs' AND a = 2", ["2"], null),
        new([.. TandU], "SELECT a FROM t WHERE \"\" = '' ORDER BY a", ["1", "2"], null),
        new([.. TandU], "SELECT \"x\"\"y\" FROM t WHERE a = 1", ["x\"y"], null),
        new([.. TOnly], "SELECT \"xs\" FROM t WHERE a = 1", ["xs"], null),
        new([.. TOnly], "SELECT \"xs\", a FROM t WHERE a = 1", ["xs|1"], null),
        new([.. TOnly], "SELECT a FROM t WHERE \"xs\" = 'xs'", ["1", "2"], null),
        new([.. TOnly], "SELECT * FROM t WHERE s = \"xs\"", ["2|xs"], null),
        new([.. TOnly], "SELECT a FROM t WHERE \"s\" = 'xs'", ["2"], null),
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
    public void Execute_DoubleQuotedNames_AreResolvedAsSqlite(int index, bool singleFile)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            if (script.Error is not null)
            {
                var error = Assert.ThrowsAny<Exception>(() => Rows(db, script.Statement));
                Assert.Equal(script.Error, error.GetBaseException().Message);
            }
            else
            {
                Assert.Equal(script.Expected!, Rows(db, script.Statement));
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false, "SELECT \"xs\" FROM t ORDER BY a")]
    [InlineData(true, "SELECT \"xs\" FROM t ORDER BY a")]
    [InlineData(false, "SELECT \"xs\" FROM t WHERE a = 1")]
    [InlineData(true, "SELECT \"xs\" FROM t WHERE a = 1")]
    public void Select_DoubleQuotedLiteral_IsNamedAsWritten(bool singleFile, string sql)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var statement in TOnly)
            {
                db.ExecuteSQL(statement);
            }

            var row = Assert.Single(db.ExecuteQuery(sql).Take(1));
            Assert.Equal("xs", Assert.Single(row.Keys));
            Assert.Equal("xs", row["xs"]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        double d when d == Math.Floor(d) => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
