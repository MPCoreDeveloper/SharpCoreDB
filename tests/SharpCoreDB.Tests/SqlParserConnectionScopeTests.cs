// <copyright file="SqlParserConnectionScopeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Connection-scope caching canaries for spec 019 T008 (R4): the cached plan computes the seven-text-check
/// decision once and the PostgreSQL/T-SQL profile check stays per parser, preserving the old
/// <c>SqlScalarExpression.UseConnection</c> semantics exactly for every SQL string and profile.
/// </summary>
public sealed class SqlParserConnectionScopeTests
{
    private const string CreateTableSql = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
    private const string CreateSequenceSql = "CREATE SEQUENCE s START WITH 5 INCREMENT BY 2";

    /// <summary>
    /// R4: every special token sets the cached text flag, a plain SELECT clears it (and a literal containing the
    /// token keeps the old conservative true result), and cached execution returns the same rows as the general
    /// parser for each shape — SELECT list, WHERE, ORDER BY and native/sequence spellings.
    /// </summary>
    [Fact]
    public void ExecuteQueryPlan_SpecialFunctions_RequireConnectionLikeBaseline()
    {
        using var host = new DialectProfileTestHost("SCDB_ConnScope_R4", "r4");
        using var db = (Database)host.Open(SqlDialectKind.Native, singleFile: false);
        db.ExecuteSQL(CreateTableSql);
        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");

        var cases = new (string Sql, bool RequiresScope, string? PrimeSql)[]
        {
            ("SELECT changes() AS v FROM t ORDER BY id", true, null),
            ("SELECT id FROM t WHERE changes() >= 0 ORDER BY id", true, null),
            ("SELECT id FROM t ORDER BY last_insert_rowid() = 2, id", true, null),
            ("SELECT LAST_INSERT_ROWID() AS v FROM t WHERE id = 1", true, null),
            ("SELECT lastval() AS v", true, "SELECT nextval('s')"),
            ("SELECT NEXT VALUE FOR s AS v", true, null),
            ("select CHANGES() as v from t order by id", true, null),
            ("SELECT 'CHANGES' AS v FROM t ORDER BY id", true, null),
            ("SELECT NEXTVAL('s') AS v", true, null),
            ("SELECT CURRVAL('s') AS v", true, "SELECT nextval('s')"),
            ("SELECT SETVAL('s', 100, false) AS v", true, null),
            ("SELECT * FROM t ORDER BY id", false, null),
        };

        foreach (var (sql, requiresScope, primeSql) in cases)
        {
            var entry = db.GetOrAddPlan(sql, null, SqlCommandType.SELECT);
            Assert.NotNull(entry);
            var plan = entry.CachedPlan;
            Assert.True(
                plan.UsesConnectionScopedFunctions == requiresScope,
                $"plan flag for `{sql}` was {plan.UsesConnectionScopedFunctions}, expected {requiresScope}");

            ResetSequence(db);
            if (primeSql is not null)
            {
                _ = db.ExecuteQuery(primeSql);
            }

            var cachedRows = db.ExecuteQuery(sql);

            ResetSequence(db);
            if (primeSql is not null)
            {
                _ = db.ExecuteQuery(primeSql);
            }

            var generalRows = db.SharedSqlParser.ExecuteQuery(sql);
            AssertSameRows(generalRows, cachedRows);
        }
    }

    /// <summary>
    /// The cached-plan overload activates the connection scope for native special-function plans and for every plan
    /// on the PostgreSQL/T-SQL profiles (the old profile rule), and leaves a plain native plan inactive.
    /// </summary>
    [Fact]
    public void UseConnection_CachedPlan_MatchesProfileAndFlagSemantics()
    {
        using var nativeHost = new DialectProfileTestHost("SCDB_ConnScope_Native", "native");
        using var nativeDb = (Database)nativeHost.Open(SqlDialectKind.Native, singleFile: false);
        nativeDb.ExecuteSQL(CreateTableSql);

        var plainPlan = nativeDb.GetOrAddPlan("SELECT * FROM t ORDER BY id", null, SqlCommandType.SELECT)!.CachedPlan;
        var specialPlan = nativeDb.GetOrAddPlan("SELECT changes() AS v", null, SqlCommandType.SELECT)!.CachedPlan;
        Assert.False(plainPlan.UsesConnectionScopedFunctions);
        Assert.True(specialPlan.UsesConnectionScopedFunctions);

        using (SqlScalarExpression.UseConnection(nativeDb.SharedSqlParser, plainPlan))
        {
            Assert.Null(SqlScalarExpression.CurrentConnection);
        }

        using (SqlScalarExpression.UseConnection(nativeDb.SharedSqlParser, specialPlan))
        {
            Assert.Same(nativeDb.SharedSqlParser, SqlScalarExpression.CurrentConnection);
        }

        using var pgHost = new DialectProfileTestHost("SCDB_ConnScope_Pg", "pg");
        using var pgDb = (Database)pgHost.Open(SqlDialectKind.Postgres, singleFile: false);
        pgDb.ExecuteSQL(CreateTableSql);
        var pgPlan = pgDb.GetOrAddPlan("SELECT * FROM t ORDER BY id", null, SqlCommandType.SELECT)!.CachedPlan;
        Assert.False(pgPlan.UsesConnectionScopedFunctions);

        using (SqlScalarExpression.UseConnection(pgDb.SharedSqlParser, pgPlan))
        {
            Assert.Same(pgDb.SharedSqlParser, SqlScalarExpression.CurrentConnection);
        }

        using var tsqlHost = new DialectProfileTestHost("SCDB_ConnScope_Tsql", "tsql");
        using var tsqlDb = (Database)tsqlHost.Open(SqlDialectKind.TSql, singleFile: false);
        tsqlDb.ExecuteSQL(CreateTableSql);
        var tsqlPlan = tsqlDb.GetOrAddPlan("SELECT * FROM t ORDER BY id", null, SqlCommandType.SELECT)!.CachedPlan;
        Assert.False(tsqlPlan.UsesConnectionScopedFunctions);

        using (SqlScalarExpression.UseConnection(tsqlDb.SharedSqlParser, tsqlPlan))
        {
            Assert.Same(tsqlDb.SharedSqlParser, SqlScalarExpression.CurrentConnection);
        }
    }

    /// <summary>
    /// Repeated cached executions reuse the same plan object (and therefore the same precomputed flag) and return
    /// the same rows as the general parser; a comment containing a special token keeps the conservative true flag.
    /// </summary>
    [Fact]
    public void ExecuteQueryPlan_RepeatedExecution_ReusesCachedPlanAndPreservesParity()
    {
        using var host = new DialectProfileTestHost("SCDB_ConnScope_Repeat", "repeat");
        using var db = (Database)host.Open(SqlDialectKind.Native, singleFile: false);
        db.ExecuteSQL(CreateTableSql);
        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");

        var sql = "SELECT changes() AS v, last_insert_rowid() AS r FROM t ORDER BY id";
        var firstPlan = db.GetOrAddPlan(sql, null, SqlCommandType.SELECT)!.CachedPlan;
        var secondPlan = db.GetOrAddPlan(sql, null, SqlCommandType.SELECT)!.CachedPlan;
        Assert.Same(firstPlan, secondPlan);
        Assert.True(firstPlan.UsesConnectionScopedFunctions);

        var firstRows = db.ExecuteQuery(sql);
        var secondRows = db.ExecuteQuery(sql);
        AssertSameRows(firstRows, secondRows);
        AssertSameRows(db.SharedSqlParser.ExecuteQuery(sql), secondRows);

        var commentSql = "SELECT 1 AS v /* SETVAL */";
        var commentPlan = db.GetOrAddPlan(commentSql, null, SqlCommandType.SELECT)!.CachedPlan;
        Assert.True(commentPlan.UsesConnectionScopedFunctions);
        AssertSameRows(db.SharedSqlParser.ExecuteQuery(commentSql), db.ExecuteQuery(commentSql));
    }

    private static void ResetSequence(Database db)
    {
        db.ExecuteSQL("DROP SEQUENCE IF EXISTS s");
        db.ExecuteSQL(CreateSequenceSql);
    }

    private static void AssertSameRows(
        List<Dictionary<string, object>> expected,
        List<Dictionary<string, object>> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Keys, actual[i].Keys);
            foreach (var (key, value) in expected[i])
            {
                Assert.Equal(
                    Normalize(value),
                    Normalize(actual[i][key]));
            }
        }
    }

    private static string Normalize(object? value) =>
        value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
}
