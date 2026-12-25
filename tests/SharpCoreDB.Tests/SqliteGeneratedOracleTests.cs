// <copyright file="SqliteGeneratedOracleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Xunit;

/// <summary>
/// A seeded generator on top of the live-SQLite oracle: instead of one hand-written case per feature it draws a
/// schema, rows and queries from a deterministic seed and compares SharpCoreDB against live SQLite on both
/// storage layouts. Every case name carries its seed, and <c>SQLITE_GENERATED_FILTER</c> re-runs one seed alone;
/// <c>SQLITE_GENERATED_SEEDS</c> widens the run locally without touching the CI budget. The generator only uses
/// SQL that the declared profile supports (see CONFORMANCE.md) and always orders by every projected column, so
/// a failing case is a real disagreement, never a tie-order artefact.
/// </summary>
public sealed class SqliteGeneratedOracleTests : IDisposable
{
    private const int DefaultSeeds = 1;

    private static readonly int[] IntPool = [-2, 0, 1, 2, 3, 5];

    private static readonly string?[] TextPool = [null, string.Empty, "a", "A", "ab", "b ", "x"];

    private static readonly string?[] JoinTextPool = [null, "p", "q", "a"];

    private readonly SqliteOracleHarness _harness = new("SCDB_SqliteGeneratedOracle", "sqlgen");

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void GeneratedCorpus_MatchesLiveSqliteOnBothStorages()
    {
        var failures = new List<string>();
        string? filter = Environment.GetEnvironmentVariable("SQLITE_GENERATED_FILTER");
        int cases = 0;

        foreach (SqliteOracleHarness.OracleCase testCase in GenerateCases(ReadSeedCount()))
        {
            if (!string.IsNullOrEmpty(filter) &&
                !testCase.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cases++;
            SqliteOracleHarness.Outcome oracle = SqliteOracleHarness.RunSqlite(testCase);
            foreach (bool singleFile in new[] { false, true })
            {
                SqliteOracleHarness.Outcome actual = _harness.RunSharpCoreDb(testCase, SqlDialectKind.Native, singleFile);
                string? difference = SqliteOracleHarness.Compare(oracle, actual, testCase.CompareError);
                if (difference is not null)
                {
                    failures.Add(
                        $"{testCase.Name} [{(singleFile ? "single-file" : "directory")}]: {difference}" +
                        $"{Environment.NewLine}    query: {testCase.Query}" +
                        $"{Environment.NewLine}    setup: {string.Join("; ", testCase.Setup)}");
                }
            }
        }

        Assert.True(cases > 0, "The generated oracle produced no cases.");
        Assert.True(
            failures.Count == 0,
            $"{failures.Count} generated case(s) disagreed with live SQLite:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    internal static IEnumerable<SqliteOracleHarness.OracleCase> GenerateCases(int seedCount)
    {
        for (int seed = 1; seed <= seedCount; seed++)
        {
            foreach (SqliteOracleHarness.OracleCase testCase in GenerateSeed(seed))
            {
                yield return testCase;
            }
        }
    }

    private static IEnumerable<SqliteOracleHarness.OracleCase> GenerateSeed(int seed)
    {
        var random = new Lcg((ulong)seed);
        List<string> setup = BuildSchemaAndRows(random);
        string name = $"seed{seed:D2}";

        int x = random.Pick(IntPool);
        int y = random.Pick(IntPool);
        string? text = random.Pick(TextPool);
        int limit = 1 + random.Next(3);
        int offset = random.Next(3);

        string[] predicates =
        [
            $"a = {random.Pick(IntPool)}",
            $"a <> {random.Pick(IntPool)}",
            $"a > {random.Pick(IntPool)}",
            $"a <= {random.Pick(IntPool)}",
            "a IS NULL",
            "a IS NOT NULL",
            $"a IN ({random.Pick(IntPool)}, {random.Pick(IntPool)})",
            $"a BETWEEN {random.Pick(IntPool)} AND {random.Pick(IntPool)}",
            $"b = {Literal(random.Pick(TextPool))}",
            $"b > {Literal(random.Pick(TextPool))}",
            $"c + a > {random.Pick(IntPool)}",
            $"b IS NULL OR a = {random.Pick(IntPool)}",
        ];
        for (int index = 0; index < predicates.Length; index++)
        {
            yield return Case(
                $"{name}_where_{index:D2}",
                setup,
                $"SELECT a, b, c FROM t WHERE {predicates[index]} ORDER BY a, b, c");
        }

        string[] queries =
        [
            "SELECT count(*) AS n, count(a) AS ca, sum(c) AS sc, min(a) AS ma, max(a) AS xa FROM t",
            $"SELECT count(*) AS n, sum(c) AS s FROM t WHERE {predicates[random.Next(predicates.Length)]}",
            $"SELECT a, count(*) AS n, sum(c) AS s FROM t GROUP BY a ORDER BY a {(random.Next(2) == 0 ? "NULLS FIRST" : "NULLS LAST")}",
            "SELECT DISTINCT b FROM t ORDER BY b",
            $"SELECT a, CASE WHEN a > {x} THEN 'big' WHEN a = {x} THEN 'eq' ELSE 'small' END AS k FROM t ORDER BY a, k",
            "SELECT t.a AS ta, t.b AS tb, u.d AS ud FROM t INNER JOIN u ON u.a = t.a ORDER BY ta, tb, ud",
            "SELECT t.a AS ta, t.b AS tb, u.d AS ud FROM t LEFT JOIN u ON u.a = t.a ORDER BY ta, tb, ud",
            "SELECT a, b FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.a = t.a) ORDER BY a, b",
            "SELECT a, (SELECT count(*) FROM u WHERE u.a = t.a) AS n FROM t ORDER BY a, n",
            $"SELECT a, b FROM t ORDER BY a, b LIMIT {limit} OFFSET {offset}",
            $"SELECT a, b FROM t ORDER BY a, b LIMIT {offset}, {limit}",
            $"SELECT a, b FROM t ORDER BY a, b LIMIT -1 OFFSET {offset}",
            $"SELECT coalesce(b, 'z') AS c1, ifnull(c, {x}) AS c2, nullif(a, {x}) AS c3 FROM t ORDER BY a, b, c",
            "SELECT a || '-' || coalesce(b, '') AS k, length(b) AS l, upper(b) AS u, lower(b) AS lo, abs(c) AS ac FROM t ORDER BY a, b, c",
            "SELECT a FROM t UNION SELECT a FROM u ORDER BY a",
            "SELECT a FROM t UNION ALL SELECT a FROM u ORDER BY a",
            "SELECT a FROM t INTERSECT SELECT a FROM u ORDER BY a",
            "SELECT a FROM t EXCEPT SELECT a FROM u ORDER BY a",
            $"SELECT a, sum(c) AS s FROM t GROUP BY a HAVING count(*) > {1 + random.Next(2)} ORDER BY a",
            "SELECT a, b FROM t ORDER BY a DESC, b ASC NULLS LAST",
            "SELECT a, b FROM t ORDER BY b COLLATE NOCASE, a",
            "SELECT a, b FROM t ORDER BY a NULLS FIRST, b DESC",
        ];

        for (int index = 0; index < queries.Length; index++)
        {
            yield return Case($"{name}_query_{index:D2}", setup, queries[index]);
        }

        // DML: mutate, then read back the whole table in a deterministic order.
        var dmlSetup = new List<string>(setup)
        {
            $"UPDATE t SET c = c + 10 WHERE a = {x}",
            "DELETE FROM t WHERE b IS NULL",
            $"INSERT INTO t (a, b, c) VALUES ({y}, {Literal(text)}, {random.Pick(IntPool)})",
            "UPDATE t SET b = 'z' WHERE c IS NULL",
        };
        yield return Case($"{name}_dml_then_read", dmlSetup, "SELECT a, b, c FROM t ORDER BY a, b, c");

        // Non-query DML: both engines must succeed (or both fail) on the statement itself.
        yield return Case($"{name}_dml_delete", setup, $"DELETE FROM t WHERE a < {x}");
        yield return Case($"{name}_dml_update", setup, $"UPDATE t SET c = c + {limit} WHERE b = {Literal(text)}");

        // Error shape: an unknown column must fail on both engines (wording not compared).
        yield return Case($"{name}_error_unknown_column", setup, "SELECT missing_col FROM t ORDER BY a", compareError: false);
    }

    private static List<string> BuildSchemaAndRows(Lcg random)
    {
        var setup = new List<string>
        {
            "CREATE TABLE t (a INTEGER, b TEXT, c INTEGER)",
            "CREATE TABLE u (a INTEGER, d TEXT)",
        };

        for (int row = 0; row < 7; row++)
        {
            setup.Add(
                $"INSERT INTO t VALUES ({Literal(random.MaybeInt(IntPool))}, {Literal(random.Pick(TextPool))}, {Literal(random.MaybeInt(IntPool))})");
        }

        for (int row = 0; row < 5; row++)
        {
            setup.Add($"INSERT INTO u VALUES ({Literal(random.Pick(IntPool))}, {Literal(random.Pick(JoinTextPool))})");
        }

        return setup;
    }

    private static SqliteOracleHarness.OracleCase Case(
        string name,
        List<string> setup,
        string query,
        bool compareError = true) =>
        new(name, [.. setup], query, ForeignKeys: false, Profiles: ["Native"], Reopen: false, CompareError: compareError);

    private static string Literal(int? value) =>
        value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "NULL";

    private static string Literal(string? value) =>
        value is null ? "NULL" : "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static int ReadSeedCount()
    {
        string? raw = Environment.GetEnvironmentVariable("SQLITE_GENERATED_SEEDS");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : DefaultSeeds;
    }

    /// <summary>Deterministic 64-bit linear congruential generator — the same seed yields the same corpus on every runtime.</summary>
    private sealed class Lcg
    {
        private ulong _state;

        internal Lcg(ulong seed) => _state = (seed * 6364136223846793005UL) + 1442695040888963407UL;

        internal int Next(int max)
        {
            _state = (_state * 6364136223846793005UL) + 1442695040888963407UL;
            return (int)((_state >> 33) % (ulong)max);
        }

        internal T Pick<T>(T[] items) => items[Next(items.Length)];

        internal int? MaybeInt(int[] pool) => Next(4) == 0 ? null : Pick(pool);
    }
}
