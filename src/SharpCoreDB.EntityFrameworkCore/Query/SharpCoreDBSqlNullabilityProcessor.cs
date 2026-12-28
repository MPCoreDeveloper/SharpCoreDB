using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// The nullability processor SharpCoreDB's query pipeline uses. EF Core's own processor refuses an expression a
/// provider added to the tree, so <see cref="SharpCoreDBAggregateFunctionExpression"/> — the ordered
/// <c>group_concat(… ORDER BY …)</c> translation of issue #949 — is visited here, along with the SQL expressions its
/// arguments and orderings hold.
/// </summary>
public class SharpCoreDBSqlNullabilityProcessor : SqlNullabilityProcessor
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBSqlNullabilityProcessor"/> class.
    /// </summary>
    /// <param name="dependencies">The processor's dependencies.</param>
    /// <param name="parameters">The parameter object.</param>
    public SharpCoreDBSqlNullabilityProcessor(
        RelationalParameterBasedSqlProcessorDependencies dependencies,
        RelationalParameterBasedSqlProcessorParameters parameters)
        : base(dependencies, parameters)
    {
    }

    /// <inheritdoc />
    protected override SqlExpression VisitCustomSqlExpression(
        SqlExpression sqlExpression,
        bool allowOptimizedExpansion,
        out bool nullable)
        => sqlExpression is SharpCoreDBAggregateFunctionExpression aggregateFunctionExpression
            ? VisitAggregateFunction(aggregateFunctionExpression, out nullable)
            : base.VisitCustomSqlExpression(sqlExpression, allowOptimizedExpansion, out nullable);

    /// <summary>
    /// Visits an ordered aggregate call: its arguments and its <c>ORDER BY</c> keys are visited for their own
    /// nullability and the expression answers as its <see cref="SharpCoreDBAggregateFunctionExpression.IsNullable"/>
    /// says.
    /// </summary>
    /// <param name="aggregateFunctionExpression">The aggregate call.</param>
    /// <param name="nullable">Whether the call can answer NULL.</param>
    /// <returns>The visited aggregate call.</returns>
    protected virtual SqlExpression VisitAggregateFunction(
        SharpCoreDBAggregateFunctionExpression aggregateFunctionExpression,
        out bool nullable)
    {
        SqlExpression[]? arguments = null;
        for (var i = 0; i < aggregateFunctionExpression.Arguments.Count; i++)
        {
            var visitedArgument = Visit(aggregateFunctionExpression.Arguments[i], out _);
            if (visitedArgument != aggregateFunctionExpression.Arguments[i] && arguments is null)
            {
                arguments = new SqlExpression[aggregateFunctionExpression.Arguments.Count];
                for (var j = 0; j < i; j++)
                {
                    arguments[j] = aggregateFunctionExpression.Arguments[j];
                }
            }

            arguments?[i] = visitedArgument;
        }

        OrderingExpression[]? orderings = null;
        for (var i = 0; i < aggregateFunctionExpression.Orderings.Count; i++)
        {
            var ordering = aggregateFunctionExpression.Orderings[i];
            var visitedOrdering = ordering.Update(Visit(ordering.Expression, out _));
            if (visitedOrdering != ordering && orderings is null)
            {
                orderings = new OrderingExpression[aggregateFunctionExpression.Orderings.Count];
                for (var j = 0; j < i; j++)
                {
                    orderings[j] = aggregateFunctionExpression.Orderings[j];
                }
            }

            orderings?[i] = visitedOrdering;
        }

        // The aggregate was translated as the nullable call its provider declared; a nullable argument keeps it so.
        nullable = aggregateFunctionExpression.IsNullable;
        return arguments is not null || orderings is not null
            ? aggregateFunctionExpression.Update(
                arguments ?? aggregateFunctionExpression.Arguments,
                orderings ?? aggregateFunctionExpression.Orderings)
            : aggregateFunctionExpression;
    }
}
