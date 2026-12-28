using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using System.Linq.Expressions;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// SharpCoreDB's parameter-based SQL processor: it runs <see cref="SharpCoreDBSqlNullabilityProcessor"/> instead of
/// EF Core's default one so the ordered-aggregate expression of issue #949 is understood (its visit of a custom SQL
/// expression throws by default).
/// </summary>
public class SharpCoreDBParameterBasedSqlProcessor(
    RelationalParameterBasedSqlProcessorDependencies dependencies,
    RelationalParameterBasedSqlProcessorParameters parameters)
    : RelationalParameterBasedSqlProcessor(dependencies, parameters)
{
    /// <inheritdoc />
    protected override Expression ProcessSqlNullability(Expression queryExpression, ParametersCacheDecorator parametersDecorator)
        => new SharpCoreDBSqlNullabilityProcessor(Dependencies, Parameters).Process(queryExpression, parametersDecorator);
}
