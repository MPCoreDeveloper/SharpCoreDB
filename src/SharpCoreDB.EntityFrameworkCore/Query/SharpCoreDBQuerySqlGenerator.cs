using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Query SQL generator for SharpCoreDB.
/// Translates LINQ expressions to SharpCoreDB SQL including Sum, GroupBy, DateTime.Now.
/// </summary>
public class SharpCoreDBQuerySqlGenerator : QuerySqlGenerator
{
    private int _selectDepth;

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
    protected override Expression VisitSelect(SelectExpression selectExpression)
    {
        // Issue #947: the depth tells an entity SELECT from a nested one, so a hidden temporal period column is only
        // replaced where the entity's own row is projected.
        _selectDepth++;
        try
        {
            return base.VisitSelect(selectExpression);
        }
        finally
        {
            _selectDepth--;
        }
    }

    /// <inheritdoc />
    protected override Expression VisitProjection(ProjectionExpression projectionExpression)
    {
        // Issue #947: a hidden temporal period column (SharpCoreDB:IsHidden, the default of the EF Core 11 temporal
        // builder) does not join the entity SELECT. The outer projection carries the column's default value under the
        // same alias instead, so the shaper's ordinals stay intact while the column is never read out of the table; the
        // WHERE and ORDER BY of the same query still reference the real column, and IsHidden(false) restores the plain
        // column projection.
        if (_selectDepth == 1
            && projectionExpression.Expression is ColumnExpression columnExpression
            && columnExpression.Column is { } column
            && HiddenPeriodProperty(column) is { } property)
        {
            Sql.Append(HiddenPeriodLiteral(columnExpression, property));
            Sql.Append(" AS ");
            Sql.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(
                projectionExpression.Alias ?? columnExpression.Name));
            return projectionExpression;
        }

        return base.VisitProjection(projectionExpression);
    }

    /// <summary>
    /// The temporal period property a column maps when that period column is hidden (issue #947), or <c>null</c>.
    /// </summary>
    /// <param name="column">The store column the projection reads.</param>
    /// <returns>The hidden period property, or <c>null</c>.</returns>
    private static IProperty? HiddenPeriodProperty(IColumnBase column)
    {
        foreach (var mapping in column.PropertyMappings)
        {
            if (mapping.Property is not IProperty property
                || !SharpCoreDBTemporalPropertyExtensions.IsHidden(property)
                || property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value
                    is not string period)
            {
                continue;
            }

            if (period == SharpCoreDBTemporalPropertyExtensions.PeriodStart
                || period == SharpCoreDBTemporalPropertyExtensions.PeriodEnd)
            {
                return property;
            }
        }

        return null;
    }

    /// <summary>
    /// The SQL literal a hidden period column projects instead of the stored value (issue #947): the property's default
    /// value in the column's own store representation, so materializing the entity yields the CLR default.
    /// </summary>
    /// <param name="columnExpression">The column projection being replaced.</param>
    /// <param name="property">The hidden period property.</param>
    /// <returns>The SQL literal.</returns>
    private static string HiddenPeriodLiteral(ColumnExpression columnExpression, IProperty property)
    {
        var clrDefault = property.ClrType.IsValueType ? Activator.CreateInstance(property.ClrType) : null;
        var converter = property.GetValueConverter();
        var providerValue = converter is null ? clrDefault : converter.ConvertToProvider(clrDefault);
        return columnExpression.TypeMapping?.GenerateSqlLiteral(providerValue) ?? "NULL";
    }

    /// <summary>
    /// Issue #1082: every read of a property inside a structural type mapped to JSON (<c>ToJson()</c>) is a
    /// <see cref="JsonScalarExpression"/> — a path into the one <c>json</c> column. The relational base refuses it
    /// (<c>RelationalStrings.JsonNodeMustBeHandledByProviderSpecificVisitor</c>), so the provider answers it with the
    /// engine's tier-0 <c>json_extract(doc, '$.path')</c> (issue #953), which selects the element as its SQL value:
    /// text for a JSON string (unquoted), an integer or a real for a number, <c>1</c>/<c>0</c> for a boolean and the
    /// JSON text for an object or array. That is the same value the SQLite provider's <c>-&gt;&gt;</c> answers, and
    /// <c>json_extract</c> is the spelling the engine's own JSON path index serves (issue #957).
    /// </summary>
    /// <param name="jsonScalarExpression">The JSON path read to generate SQL for.</param>
    /// <returns>The same expression, with its SQL generated.</returns>
    protected override Expression VisitJsonScalar(JsonScalarExpression jsonScalarExpression)
    {
        if (jsonScalarExpression.Path.Count == 0)
        {
            // The whole document rather than a path into it (EF's SQLite provider also passes it through).
            Visit(jsonScalarExpression.Json);
            return jsonScalarExpression;
        }

        Sql.Append("json_extract(");
        Visit(jsonScalarExpression.Json);
        Sql.Append(", ");
        GenerateJsonPath(jsonScalarExpression.Path);
        Sql.Append(")");

        return jsonScalarExpression;
    }

    /// <summary>
    /// The JSON path argument of <see cref="VisitJsonScalar"/>: <c>'$.Address.City'</c> for a path of names and
    /// constant indexes, and a <c>||</c> concatenation (<c>'$.Items[' || @p0 || ']'</c>) where a segment is not a
    /// constant — <c>json_extract</c> takes the path as a value, so both forms are the same argument.
    /// </summary>
    /// <param name="path">The path segments EF built for the read.</param>
    private void GenerateJsonPath(IReadOnlyList<PathSegment> path)
    {
        // Each entry is either a piece of the path literal or an expression spliced into it.
        var parts = new List<(string? Literal, SqlExpression? Value)>();
        var literal = new StringBuilder("$");

        foreach (var segment in path)
        {
            if (segment.PropertyName is { } propertyName)
            {
                literal.Append('.').Append(propertyName);
                continue;
            }

            if (segment.ArrayIndex is SqlConstantExpression constant)
            {
                literal.Append('[').Append(Convert.ToString(constant.Value, CultureInfo.InvariantCulture)).Append(']');
                continue;
            }

            if (segment.ArrayIndex is { } arrayIndex)
            {
                literal.Append('[');
                parts.Add((literal.ToString(), null));
                literal.Clear();
                parts.Add((null, arrayIndex));
                literal.Append(']');
            }
        }

        parts.Add((literal.ToString(), null));

        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                Sql.Append(" || ");
            }

            if (parts[i].Literal is { } text)
            {
                Sql.Append("'").Append(text.Replace("'", "''", StringComparison.Ordinal)).Append("'");
                continue;
            }

            Visit(parts[i].Value!);
        }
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
