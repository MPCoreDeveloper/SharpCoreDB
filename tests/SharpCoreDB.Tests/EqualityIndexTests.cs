// <copyright file="EqualityIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Moq;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

/// <summary>
/// A join hashes its right side on an equality of the ON condition, and a correlated subquery over joined or derived
/// sources reads them once per statement. Neither may change an answer: every statement here runs again written so that
/// no index applies (<c>OR 1 = 0</c> beside the equality, an ON that names the enclosing row), and both must give the
/// same rows in the same order, for text that differs by case, padding or number format, for NULLs and across types.
/// </summary>
public sealed class EqualityIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_EqualityIndex_{Guid.NewGuid():N}");
    private readonly DatabaseFactory _factory;

    public EqualityIndexTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    public static TheoryData<bool, string, string, string> Joins
    {
        get
        {
            var data = new TheoryData<bool, string, string, string>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var join in (string[])["JOIN", "LEFT JOIN", "RIGHT JOIN", "FULL JOIN"])
                {
                    foreach (var (left, right) in ((string, string)[])[("t", "t"), ("n", "n"), ("t", "n"), ("n", "t"), ("f", "n"), ("f", "t"), ("nc", "nc"), ("nc", "t"), ("rt", "rt"), ("rt", "t"), ("d", "d")])
                    {
                        data.Add(singleFile, join, left, right);
                    }
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Joins))]
    public void Join_EqualityOfTwoColumns_GivesTheRowsOfAComparisonOfEveryPair(bool singleFile, string join, string left, string right)
    {
        using var open = Open(singleFile);
        string Sql(string on) => $"WITH x AS (SELECT * FROM l) SELECT x.id, r.id FROM x {join} r ON {on}";

        var indexed = Rows(open.Db, Sql($"x.{left} = r.{right}"));
        var swapped = Rows(open.Db, Sql($"r.{right} = x.{left}"));

        Assert.Equal(Rows(open.Db, Sql($"(x.{left} = r.{right} OR 1 = 0)")), indexed);
        Assert.Equal(Rows(open.Db, Sql($"(r.{right} = x.{left} OR 1 = 0)")), swapped); // the left operand's collation decides
    }

    public static TheoryData<bool, string, string> Correlations
    {
        get
        {
            var data = new TheoryData<bool, string, string>();
            foreach (var singleFile in (bool[])[false, true])
            {
                foreach (var from in (string[])["r JOIN s ON s.rid = r.id{0}", "r LEFT JOIN s ON s.rid = r.id{0}", "(SELECT id, t, n, f, nc, rt, d FROM r) AS r JOIN s ON s.rid = r.id{0}"])
                {
                    foreach (var where in (string[])["r.t = l.t", "r.n = l.n", "l.n = r.n AND r.t = l.t", "r.n = l.t", "r.t = l.n", "r.n = l.f", "r.nc = l.nc", "r.rt = l.rt", "r.t = l.t OR r.n = l.n", "r.n < l.n", "s.v = l.t"])
                    {
                        data.Add(singleFile, from, where);
                    }
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Correlations))]
    public void CorrelatedSubquery_OverJoinedSources_GivesTheRowsOfAReadForEachOuterRow(bool singleFile, string from, string where)
    {
        using var open = Open(singleFile);
        string Sql(string on) => $"SELECT id, (SELECT group_concat(r.id || ':' || COALESCE(s.v, '-')) FROM {string.Format(CultureInfo.InvariantCulture, from, on)} WHERE {where}) AS g FROM l ORDER BY id";

        Assert.Equal(Rows(open.Db, Sql(" AND l.id = l.id")), Rows(open.Db, Sql(string.Empty)));
    }

    [Fact]
    public void ExecuteSelect_CorrelatedSubqueryOverAJoin_ReadsEachSourceOnce()
    {
        var (executor, tables) = Executor(
            ("a", ["id", "name"], [.. Enumerable.Range(1, 20).Select(static i => Row(("id", (long)i), ("name", $"n{i}")))]),
            ("b", ["id", "name"], [.. Enumerable.Range(1, 20).Select(static i => Row(("id", (long)i), ("name", $"n{i}")))]),
            ("c", ["bid", "v"], [.. Enumerable.Range(1, 20).Select(static i => Row(("bid", (long)i), ("v", $"v{i}")))]));

        var rows = Select(executor, "SELECT id, (SELECT c.v FROM b JOIN c ON c.bid = b.id WHERE b.name = a.name) AS v FROM a ORDER BY id");

        Assert.Equal(Enumerable.Range(1, 20).Select(static i => $"{i}|v{i}"), rows);
        Assert.Equal(20, executor.StandaloneSourceReuses);
        Assert.Equal(1, executor.HashedJoins);
        tables["b"].Verify(static t => t.Select(null, null, true, false), Times.Once);
        tables["c"].Verify(static t => t.Select(null, null, true, false), Times.Once);
    }

    [Fact]
    public void ExecuteSelect_JoinThatReadsTheEnclosingRow_IsReadForEachRow()
    {
        var (executor, _) = Executor(
            ("a", ["id"], [Row(("id", 1L)), Row(("id", 2L))]),
            ("b", ["id"], [Row(("id", 1L)), Row(("id", 2L))]),
            ("c", ["bid", "v"], [Row(("bid", 1L), ("v", "x")), Row(("bid", 2L), ("v", "y"))]));

        var rows = Select(executor, "SELECT id, (SELECT c.v FROM b JOIN c ON c.bid = a.id WHERE b.id = a.id) AS v FROM a ORDER BY id");

        Assert.Equal(["1|x", "2|y"], rows);
        Assert.Equal(0, executor.StandaloneSourceReuses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CorrelatedSubquery_WithItsOwnCte_ReadsTheCteAgainForEachStepAndOuterRow(bool singleFile)
    {
        using var open = Open(singleFile);
        const string recursive = "SELECT id, (SELECT COUNT(*) FROM (WITH RECURSIVE c(v) AS (SELECT 1 UNION ALL SELECT v + 1 FROM c WHERE v < l.id) SELECT v FROM c) AS k WHERE k.v > 0) FROM l WHERE id BETWEEN 1 AND 4 ORDER BY id";
        const string joined = "SELECT id, (SELECT MAX(k.v) FROM (WITH c(v) AS (SELECT l.id + 10) SELECT c.v FROM c JOIN r ON r.id < 2 WHERE c.v > 0) AS k) FROM l WHERE id BETWEEN 1 AND 3 ORDER BY id";

        Assert.Equal(["1|1", "2|2", "3|3", "4|4"], Rows(open.Db, recursive));
        Assert.Equal(["1|11", "2|12", "3|13"], Rows(open.Db, joined));
    }

    [Fact]
    public void Parse_LongValuesList_AllocatesInProportionToItsLength()
    {
        static long Allocated(int rows)
        {
            var sql = new StringBuilder("SELECT a FROM (VALUES ");
            sql.AppendJoin(", ", Enumerable.Range(0, rows).Select(static i => $"({i}, 'name {i}', NULL, TRUE)")).Append(") AS v(a, b, c, d)");
            var text = sql.ToString();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.NotNull(SqlParser.ParseStrictWithEnhancedParser(text));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Allocated(10);
        long small = Allocated(200);
        long large = Allocated(1600);

        // Eight times the rows: a copy of the rest of the statement for every token made this about sixty-four times.
        Assert.True(large < small * 16, $"200 rows allocated {small:N0} bytes and 1,600 rows {large:N0}");
    }

    private static List<string> Select(AstExecutor executor, string sql) =>
        [.. executor.ExecuteSelect((SelectNode)SqlParser.ParseStrictWithEnhancedParser(sql)).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static (AstExecutor Executor, Dictionary<string, Mock<ITable>> Tables) Executor(
        params (string Name, string[] Columns, Dictionary<string, object>[] Rows)[] tables)
    {
        var mocks = new Dictionary<string, Mock<ITable>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, columns, rows) in tables)
        {
            var mock = new Mock<ITable>();
            mock.Setup(static t => t.Columns).Returns([.. columns]);
            mock.Setup(static t => t.Select(null, null, true, false)).Returns([.. rows]);
            mocks[name] = mock;
        }

        return (new AstExecutor(mocks.ToDictionary(static m => m.Key, static m => m.Value.Object, StringComparer.OrdinalIgnoreCase), noEncrypt: false), mocks);
    }

    private static Dictionary<string, object> Row(params (string Key, object Value)[] values) =>
        values.ToDictionary(static v => v.Key, static v => v.Value, StringComparer.OrdinalIgnoreCase);

    private static string Text(object? value) => value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private sealed record OpenDatabase(IDatabase Db) : IDisposable
    {
        public void Dispose() => (Db as IDisposable)?.Dispose();
    }

    private OpenDatabase Open(bool singleFile)
    {
        var db = _factory.Create(Path.Combine(_root, singleFile ? "e.scdb" : "e"), "pw");
        string[] texts = ["'a'", "'A'", "'1'", "'1.0'", "'01'", "'a '", "' a'", "''", "NULL", "'b'", "'1.5'", "'ÿ'"];
        string[] numbers = ["1", "2", "1", "NULL", "3", "0", "-1", "1", "5", "2", "7", "10"];
        string[] floats = ["1.0", "1.5", "2", "NULL", "0", "3.25", "-1", "1", "5", "2.0", "7", "10"];
        foreach (var (table, shift) in ((string, int)[])[("l", 0), ("r", 5)])
        {
            db.ExecuteSQL($"CREATE TABLE {table} (id INTEGER, t TEXT, n INTEGER, f REAL, nc TEXT COLLATE NOCASE, rt TEXT COLLATE RTRIM, d DATETIME)");
            db.ExecuteBatchSQL([.. Enumerable.Range(0, texts.Length).Select(i =>
            {
                int at = (i + shift) % texts.Length;
                return $"INSERT INTO {table} VALUES ({i}, {texts[at]}, {numbers[at]}, {floats[at]}, {texts[at]}, {texts[at]}, '2026-01-{at % 4 + 1:00} 00:00:00')";
            })]);
        }

        db.ExecuteSQL("CREATE TABLE s (rid INTEGER, v TEXT)");
        db.ExecuteBatchSQL([.. Enumerable.Range(0, 14).Select(static i => $"INSERT INTO s VALUES ({i % 10}, '{(i % 3 == 0 ? "a" : i.ToString(CultureInfo.InvariantCulture))}')")]);
        return new OpenDatabase(db);
    }
}
