using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Linq.Expressions;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Query SQL generator for SharpCoreDB.
/// Translates LINQ expressions to SharpCoreDB SQL including Sum, GroupBy, DateTime.Now.
/// </summary>
public class SharpCoreDBQuerySqlGenerator : QuerySqlGenerator
{
    /// <summary>
    /// Initializes a new instance of the SharpCoreDBQuerySqlGenerator class.
    /// </summary>
    public SharpCoreDBQuerySqlGenerator(QuerySqlGeneratorDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override Expression VisitExtension(Expression extensionExpression)
    {
        // Issue #949: an aggregate that carries its own ORDER BY (group_concat(value, separator ORDER BY key DESC)),
        // the SQLite 3.44 spelling EF Core 11 uses for string.Join/string.Concat over a grouping.
        if (extensionExpression is SharpCoreDBAggregateFunctionExpression aggregateFunctionExpression)
        {
            GenerateAggregateFunction(aggregateFunctionExpression);
            return extensionExpression;
        }

        return base.VisitExtension(extensionExpression);
    }

    /// <summary>
    /// Renders an aggregate call that holds an <c>ORDER BY</c> inside its parentheses:
    /// <c>group_concat(value, separator ORDER BY key DESC, other ASC)</c> (issue #949).
    /// </summary>
    /// <param name="aggregateFunctionExpression">The aggregate call to render.</param>
    private void GenerateAggregateFunction(SharpCoreDBAggregateFunctionExpression aggregateFunctionExpression)
    {
        Sql.Append(aggregateFunctionExpression.Name).Append("(");

        for (var i = 0; i < aggregateFunctionExpression.Arguments.Count; i++)
        {
            if (i > 0)
            {
                Sql.Append(", ");
            }

            Visit(aggregateFunctionExpression.Arguments[i]);
        }

        if (aggregateFunctionExpression.Orderings.Count > 0)
        {
            Sql.Append(" ORDER BY ");

            for (var i = 0; i < aggregateFunctionExpression.Orderings.Count; i++)
            {
                if (i > 0)
                {
                    Sql.Append(", ");
                }

                Visit(aggregateFunctionExpression.Orderings[i]);
            }
        }

        Sql.Append(")");
    }

    /// <inheritdoc />
    protected override Expression VisitCollate(CollateExpression collateExpression)
    {
        Visit(collateExpression.Operand);
        Sql.Append(" COLLATE ");
        Sql.Append(collateExpression.Collation);
        return collateExpression;
    }

    /// <inheritdoc />
    protected override Expression VisitSqlFunction(SqlFunctionExpression sqlFunctionExpression)
    {
        // Handle custom function translations
        if (sqlFunctionExpression.Name.Equals("SUM", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("SUM(");
            if (sqlFunctionExpression.Arguments.Count > 0)
                Visit(sqlFunctionExpression.Arguments[0]);
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        if (sqlFunctionExpression.Name.Equals("AVG", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("AVG(");
            if (sqlFunctionExpression.Arguments.Count > 0)
                Visit(sqlFunctionExpression.Arguments[0]);
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        if (sqlFunctionExpression.Name.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("COUNT(");
            if (sqlFunctionExpression.Arguments.Count > 0)
            {
                Visit(sqlFunctionExpression.Arguments[0]);
            }
            else
            {
                Sql.Append("*");
            }
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        // Handle DateTime.Now => NOW()
        if (sqlFunctionExpression.Name.Equals("NOW", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("NOW()");
            return sqlFunctionExpression;
        }

        // Handle DATEADD
        if (sqlFunctionExpression.Name.Equals("DATEADD", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("DATEADD(");
            for (var i = 0; i < sqlFunctionExpression.Arguments.Count; i++)
            {
                if (i > 0)
                {
                    Sql.Append(", ");
                }
                Visit(sqlFunctionExpression.Arguments[i]);
            }
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        // Handle STRFTIME
        if (sqlFunctionExpression.Name.Equals("STRFTIME", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("STRFTIME(");
            for (var i = 0; i < sqlFunctionExpression.Arguments.Count; i++)
            {
                if (i > 0)
                {
                    Sql.Append(", ");
                }
                Visit(sqlFunctionExpression.Arguments[i]);
            }
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        // Handle GROUP_CONCAT
        if (sqlFunctionExpression.Name.Equals("GROUP_CONCAT", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("GROUP_CONCAT(");
            for (var i = 0; i < sqlFunctionExpression.Arguments.Count; i++)
            {
                if (i > 0)
                {
                    Sql.Append(", ");
                }
                Visit(sqlFunctionExpression.Arguments[i]);
            }
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        // Handle GRAPH_TRAVERSE
        if (sqlFunctionExpression.Name.Equals("GRAPH_TRAVERSE", StringComparison.OrdinalIgnoreCase))
        {
            Sql.Append("GRAPH_TRAVERSE(");
            for (var i = 0; i < sqlFunctionExpression.Arguments.Count; i++)
            {
                if (i > 0)
                    Sql.Append(", ");
                Visit(sqlFunctionExpression.Arguments[i]);
            }
            Sql.Append(")");
            return sqlFunctionExpression;
        }

        return base.VisitSqlFunction(sqlFunctionExpression);
    }

    /// <inheritdoc />
    protected override void GenerateLimitOffset(SelectExpression selectExpression)
    {
        // SharpCoreDB supports LIMIT/OFFSET syntax
        if (selectExpression.Limit != null)
        {
            Sql.AppendLine().Append("LIMIT ");
            Visit(selectExpression.Limit);
        }

        if (selectExpression.Offset != null)
        {
            if (selectExpression.Limit == null)
            {
                Sql.AppendLine().Append("LIMIT -1");
            }

            Sql.Append(" OFFSET ");
            Visit(selectExpression.Offset);
        }
    }

    /// <inheritdoc />
    protected override Expression VisitSqlBinary(SqlBinaryExpression sqlBinaryExpression)
    {
        // Handle binary operations with proper operator precedence
        var requiresParentheses = RequiresParentheses(sqlBinaryExpression, sqlBinaryExpression.Left);

        if (requiresParentheses)
        {
            Sql.Append("(");
        }

        Visit(sqlBinaryExpression.Left);

        if (requiresParentheses)
        {
            Sql.Append(")");
        }

        Sql.Append(GetOperator(sqlBinaryExpression));

        requiresParentheses = RequiresParentheses(sqlBinaryExpression, sqlBinaryExpression.Right);

        if (requiresParentheses)
        {
            Sql.Append("(");
        }

        Visit(sqlBinaryExpression.Right);

        if (requiresParentheses)
        {
            Sql.Append(")");
        }

        return sqlBinaryExpression;
    }

    /// <inheritdoc />
    protected override Expression VisitSqlConstant(SqlConstantExpression sqlConstantExpression)
    {
        // Harden DateTime handling: if a DateTime constant slips through without the
        // ValueConverter (e.g. in some query paths), convert it to ISO-8601 string.
        if (sqlConstantExpression.Value is DateTime dt)
        {
            var iso = dt.ToUniversalTime().ToString("o");
            Sql.Append($"'{iso}'");
            return sqlConstantExpression;
        }

        if (sqlConstantExpression.Value is DateTimeOffset dto)
        {
            var iso = dto.UtcDateTime.ToString("o");
            Sql.Append($"'{iso}'");
            return sqlConstantExpression;
        }

        return base.VisitSqlConstant(sqlConstantExpression);
    }

    // DateTime comparisons are supported via the standard binary visitor above.
    // DateTime values are stored/retrieved using TEXT (ISO-8601) + ValueConverter,
    // exactly like the official SQLite provider and LiteDB.
    // in-memory and persisted scenarios (including UTC-normalized DateTime values).

    /// <summary>
    /// Gets the operator string for the given binary expression.
    /// </summary>
    /// <param name="binaryExpression">The binary expression.</param>
    /// <returns>The operator string.</returns>
    protected override string GetOperator(SqlBinaryExpression binaryExpression)
    {
        return binaryExpression.OperatorType switch
        {
            ExpressionType.Equal => " = ",
            ExpressionType.NotEqual => " <> ",
            ExpressionType.GreaterThan => " > ",
            ExpressionType.GreaterThanOrEqual => " >= ",
            ExpressionType.LessThan => " < ",
            ExpressionType.LessThanOrEqual => " <= ",
            ExpressionType.AndAlso => " AND ",
            ExpressionType.OrElse => " OR ",
            ExpressionType.Add => " + ",
            ExpressionType.Subtract => " - ",
            ExpressionType.Multiply => " * ",
            ExpressionType.Divide => " / ",
            ExpressionType.Modulo => " % ",
            _ => throw new InvalidOperationException($"Unsupported operator: {binaryExpression.OperatorType}")
        };
    }

    private static bool RequiresParentheses(SqlBinaryExpression parent, SqlExpression child)
    {
        if (child is SqlBinaryExpression childBinary)
        {
            var precedence = GetPrecedence(parent.OperatorType);
            var childPrecedence = GetPrecedence(childBinary.OperatorType);
            return precedence > childPrecedence;
        }

        return false;
    }

    private static int GetPrecedence(ExpressionType operatorType)
    {
        return operatorType switch
        {
            ExpressionType.OrElse => 0,
            ExpressionType.AndAlso => 1,
            ExpressionType.Equal or ExpressionType.NotEqual => 2,
            ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual or
            ExpressionType.LessThan or ExpressionType.LessThanOrEqual => 3,
            ExpressionType.Add or ExpressionType.Subtract => 4,
            ExpressionType.Multiply or ExpressionType.Divide or ExpressionType.Modulo => 5,
            _ => 6
        };
    }
}
