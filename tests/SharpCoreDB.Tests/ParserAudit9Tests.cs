// <copyright file="ParserAudit9Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Behaviour pin for audit #9 (2026-12-16): the parser's static keyword/function lookups moved to
/// <c>FrozenSet&lt;string&gt;</c> with their original comparer semantics (now case-insensitive for the function
/// name sets so no upper-case copy is needed) and the char-set scans moved to static <c>SearchValues&lt;char&gt;</c>.
/// These tests pin the observable contracts: case-insensitive membership, the scanner's quoting/qualification/AS
/// rules, identifier unquoting, and the simple-SELECT shape detector.
/// </summary>
public sealed class ParserAudit9Tests
{
    [Fact]
    public void IsKnown_MatchesEveryCategoryInAnyCase()
    {
        Assert.True(SqlFunctionNames.IsKnown("abs"));
        Assert.True(SqlFunctionNames.IsKnown("ABS"));
        Assert.True(SqlFunctionNames.IsKnown("Coalesce"));
        Assert.True(SqlFunctionNames.IsKnown("row_number"));
        Assert.True(SqlFunctionNames.IsKnown("select"));
        Assert.True(SqlFunctionNames.IsKnown("vec_distance_cosine"));
        Assert.True(SqlFunctionNames.IsKnown("percentile_cont"));
        Assert.False(SqlFunctionNames.IsKnown("definitely_not_a_function"));
        Assert.False(SqlFunctionNames.IsKnown(string.Empty));
    }

    [Fact]
    public void IsScalarFunction_IsCaseInsensitive()
    {
        Assert.True(SqlScalarExpression.IsScalarFunction("upper"));
        Assert.True(SqlScalarExpression.IsScalarFunction("Upper"));
        Assert.True(SqlScalarExpression.IsScalarFunction("coalesce"));
        Assert.False(SqlScalarExpression.IsScalarFunction("not_a_scalar_function"));
    }

    [Fact]
    public void FindUnknownCall_PinsTheScannerRules()
    {
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT abs(-1), lower('X'), coalesce(NULL, 1) FROM t"));
        Assert.Equal("bogus_fn", SqlFunctionNames.FindUnknownCall("SELECT bogus_fn(x) FROM t"));
        Assert.Equal("bogus_fn", SqlFunctionNames.FindUnknownCall("SELECT bogus_fn (x) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT x.unknown_fn(1) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT CAST(x AS DECIMAL(10, 2)) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT [bogus_fn](x) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT `bogus_fn`(x) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT \"bogus_fn\"(x) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT 'bogus_fn(x)' FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT 1 + 2"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT unknown word without parenthesis"));
    }

    [Fact]
    public void UnquoteSimpleIdentifiers_UnquotesSimpleNamesAndKeepsKeywordsQuoted()
    {
        Assert.Equal(
            "SELECT col_id, [order] FROM tbl WHERE name = 'x' AND [weird name] = 1",
            SqlParser.UnquoteSimpleIdentifiers("SELECT [col_id], [order] FROM [tbl] WHERE [name] = 'x' AND [weird name] = 1"));
        Assert.Equal("SELECT a_x FROM tbl", SqlParser.UnquoteSimpleIdentifiers("SELECT [a]_x FROM [tbl]"));
        Assert.Equal("SELECT [5] FROM tbl", SqlParser.UnquoteSimpleIdentifiers("SELECT [5] FROM [tbl]"));
        Assert.Equal("SELECT * FROM tbl", SqlParser.UnquoteSimpleIdentifiers("SELECT * FROM `tbl`"));
        Assert.Equal("SELECT '[not]' FROM tbl", SqlParser.UnquoteSimpleIdentifiers("SELECT '[not]' FROM [tbl]"));
        Assert.Equal("SELECT * FROM t WHERE a = 1", SqlParser.UnquoteSimpleIdentifiers("SELECT * FROM t WHERE a = 1"));
    }

    [Fact]
    public void FindUnknownCall_SurvivesTheCacheClearBoundary()
    {
        // 1,100 distinct texts crosses the 1,024-entry cache boundary, so the clear-and-reset gate runs and
        // the cache is rebuilt; results must stay identical before, across and after the clear.
        for (int i = 0; i < 1_100; i++)
        {
            Assert.Null(SqlFunctionNames.FindUnknownCall($"SELECT ABS(col_{i}) FROM t_{i}"));
        }

        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT ABS(col_0) FROM t_0"));
        Assert.Equal("bogus_after_clear", SqlFunctionNames.FindUnknownCall("SELECT bogus_after_clear(x) FROM t"));
        Assert.Equal("bogus_after_clear", SqlFunctionNames.FindUnknownCall("SELECT bogus_after_clear(x) FROM t"));
        Assert.Null(SqlFunctionNames.FindUnknownCall("SELECT LOWER(name) FROM t"));
    }

    [Fact]
    public void TryParse_SurvivesTheExpressionCacheClearBoundary()
    {
        // 4,200 distinct expressions crosses the 4,096-entry expression-cache boundary: the gate clears the
        // cache and the counter resets, and every parse still yields a computed node.
        int parsed = 0;
        for (int i = 0; i < 4_200; i++)
        {
            if (SqlScalarExpression.TryParse($"col_{i} + {i}", out var node) && node is not null)
            {
                parsed++;
            }
        }

        Assert.Equal(4_200, parsed);
        Assert.True(SqlScalarExpression.TryParse("col_0 + 0", out var again));
        Assert.True(SqlScalarExpression.IsComputed(again));
    }

    [Fact]
    public void SimpleSelectPlan_DetectsSimpleShapesAndRejectsComplexTokens()
    {
        var parts = "SELECT * FROM docs WHERE name = @n ORDER BY age LIMIT 5".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var plan = SimpleSelectPlan.TryCreate(parts);
        Assert.NotNull(plan);
        Assert.Equal("docs", plan.TableName);
        Assert.Equal("name", plan.WhereColumn);
        Assert.Equal("@n", plan.WhereParameter);
        Assert.Equal("age", plan.OrderByColumn);
        Assert.Equal(5, plan.Limit);
        Assert.True(plan.IsSelectAll);

        Assert.Null(SimpleSelectPlan.TryCreate("SELECT COUNT(id) FROM docs".Split(' ')));
        Assert.Null(SimpleSelectPlan.TryCreate("SELECT a, b FROM docs".Split(' ')));
        Assert.Null(SimpleSelectPlan.TryCreate("SELECT * FROM docs WHERE (a = 1)".Split(' ')));
    }
}
