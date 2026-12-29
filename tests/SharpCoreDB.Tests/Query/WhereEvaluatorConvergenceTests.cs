// <copyright file="WhereEvaluatorConvergenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using System.Collections.Generic;
using System.Linq;
using Moq;
using SharpCoreDB.Execution;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Epic #989, step 1 follow-up (issue #1102): the join/subquery/AST adapters route their predicates through the
/// shared condition compiler. Each case would have failed on the former private evaluator (for example the old
/// join evaluator read <c>n IS NOT 10</c> as an unknown operator, and the subquery evaluator returned no row).
/// Rows mirror SQLite 3.x: <c>(1,10)</c>, <c>(2,20)</c>, <c>(3,NULL)</c>, <c>(4,0)</c>.
/// </summary>
public sealed class WhereEvaluatorConvergenceTests
{
    private static Dictionary<string, object> Row(int id, object? n) =>
        new(StringComparer.OrdinalIgnoreCase) { ["id"] = id, ["n"] = n!, ["a"] = id == 1 ? "x" : id == 2 ? "y" : "w" };

    public static TheoryData<string, int[]> PredicateCases => new()
    {
        { "n IS 10", [1] },
        { "n IS NOT 10", [2, 3, 4] },
        { "n-10", [2, 4] },
        { "NOT (n-10)", [1] },
        { "n<20 IS 1", [1, 4] },
        { "NOT n", [4] },
        { "a='x'OR a='y'", [1, 2] },
    };

    [Theory]
    [MemberData(nameof(PredicateCases))]
    public void EvaluateJoinWhere_UsesSharedPredicateSemantics(string predicate, int[] expectedIds)
    {
        var rows = new[] { Row(1, 10), Row(2, 20), Row(3, null), Row(4, 0) };

        var actual = rows.Where(row => SqlParser.EvaluateJoinWhere(row, predicate)).Select(static row => (int)row["id"]).ToArray();

        Assert.Equal(expectedIds, actual);
    }

    [Theory]
    [MemberData(nameof(PredicateCases))]
    public void CompileWhereClause_UsesSharedPredicateSemantics(string predicate, int[] expectedIds)
    {
        var rows = new[] { Row(1, 10), Row(2, 20), Row(3, null), Row(4, 0) };
        var compiled = SqlParserPerformanceOptimizations.CompileWhereClause(predicate);

        var actual = rows.Where(compiled).Select(static row => (int)row["id"]).ToArray();

        Assert.Equal(expectedIds, actual);
    }

    [Fact]
    public void SubqueryExecutor_WhereCondition_UsesSharedPredicateSemantics()
    {
        var table = new Mock<ITable>(MockBehavior.Strict);
        table.Setup(t => t.Select(null, null, true)).Returns([
            Row(1, 10),
            Row(2, 20),
            Row(3, null),
            Row(4, 0),
        ]);

        var executor = new SubqueryExecutor(
            new Dictionary<string, ITable>(StringComparer.OrdinalIgnoreCase) { ["t"] = table.Object },
            new SubqueryCache());
        var subquery = new SubqueryExpressionNode
        {
            Query = new SelectNode
            {
                Columns = [new ColumnNode { Name = "id" }],
                From = new FromNode { TableName = "t" },
                Where = new WhereNode
                {
                    Condition = new BinaryExpressionNode
                    {
                        Left = new ColumnReferenceNode { ColumnName = "n" },
                        Operator = "IS NOT",
                        Right = new LiteralNode { Value = 10 }
                    }
                }
            }
        };

        var values = executor.ExecuteIn(subquery);

        Assert.Equal([2, 3, 4], values.Select(static v => Convert.ToInt32(v)).Order().ToArray());
    }

    [Fact]
    public void AstExecutor_WhereCondition_MatchesSharedPredicateSemantics()
    {
        var table = new Mock<ITable>(MockBehavior.Strict);
        table.Setup(t => t.Select(null, null, true, false)).Returns([
            Row(1, 10),
            Row(2, 20),
            Row(3, null),
            Row(4, 0),
        ]);
        var executor = new AstExecutor(
            new Dictionary<string, ITable>(StringComparer.OrdinalIgnoreCase) { ["t"] = table.Object },
            noEncrypt: false);
        var select = (SelectNode)SqlParser.ParseStrictWithEnhancedParser("SELECT id FROM t WHERE NOT n ORDER BY id");

        var rows = executor.ExecuteSelect(select);

        Assert.Equal(["4"], rows.Select(static row => Convert.ToString(row["id"])));
    }
}
