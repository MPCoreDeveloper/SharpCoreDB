using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using System.Linq.Expressions;
using System.Reflection;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Rewrites SharpCoreDB-specific LINQ methods into translatable query patterns.
/// </summary>
public sealed class SharpCoreDBQueryTranslationPreprocessor(
    QueryTranslationPreprocessorDependencies dependencies,
    RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
    QueryCompilationContext queryCompilationContext)
    : RelationalQueryTranslationPreprocessor(dependencies, relationalDependencies, queryCompilationContext)
{
    /// <inheritdoc />
    public override Expression Process(Expression query)
    {
        var rewritten = new TraverseMethodRewritingVisitor().Visit(query);
        return base.Process(rewritten);
    }

    private sealed class TraverseMethodRewritingVisitor : ExpressionVisitor
    {
        private static readonly MethodInfo _traverseMethod =
            typeof(GraphTraversalQueryableExtensions)
                .GetMethods()
                .First(m => m.Name == nameof(GraphTraversalQueryableExtensions.Traverse)
                    && m.GetParameters().Length == 5);

        private static readonly MethodInfo _selectMethod =
            typeof(Queryable)
                .GetMethods()
                .First(m => m.Name == nameof(Queryable.Select)
                    && m.GetParameters().Length == 2);

        protected override Expression VisitNew(NewExpression node)
        {
            var visited = base.VisitNew(node);
            if (visited is not NewExpression { Constructor: { } constructor } newExpression ||
                constructor.DeclaringType != typeof(DateTimeOffset))
            {
                return visited;
            }

            // Issue #948: new DateTimeOffset(dateTime[, offset]) -> EF.Functions.MakeDateTimeOffset(…). EF Core 11.0.1
            // never hands a constructor to a provider's IMethodCallTranslator, so a predicate carrying this
            // constructor was refused ("could not be translated") instead of reaching the provider's strftime
            // translation. The other DateTimeOffset constructors (year, month, day, …) are a clock face and a zone, not
            // an instant, and stay for EF to evaluate.
            var parameters = constructor.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType == typeof(DateTime))
            {
                return MakeDateTimeOffset(newExpression.Arguments[0]);
            }

            if (parameters.Length == 2 &&
                parameters[0].ParameterType == typeof(DateTime) &&
                parameters[1].ParameterType == typeof(TimeSpan))
            {
                return MakeDateTimeOffset(newExpression.Arguments[0], newExpression.Arguments[1]);
            }

            return visited;
        }

        /// <summary>Issue #948: builds the call the provider's translator answers for a DateTimeOffset ctor.</summary>
        /// <param name="arguments">The date/time, and optionally the offset.</param>
        /// <returns>The <see cref="SharpCoreDBDbFunctionsExtensions.MakeDateTimeOffset(DbFunctions, DateTime)"/> call.</returns>
        private static MethodCallExpression MakeDateTimeOffset(params Expression[] arguments) =>
            Expression.Call(
                typeof(SharpCoreDBDbFunctionsExtensions),
                nameof(SharpCoreDBDbFunctionsExtensions.MakeDateTimeOffset),
                Type.EmptyTypes,
                [Expression.Constant(EF.Functions), .. arguments]);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.IsGenericMethod
                && node.Method.GetGenericMethodDefinition() == _traverseMethod)
            {
                return RewriteTraverse(node);
            }

            return base.VisitMethodCall(node);
        }

        private static Expression RewriteTraverse(MethodCallExpression node)
        {
            var source = node.Arguments[0];
            var elementType = source.Type.GetGenericArguments().First();
            var parameter = Expression.Parameter(elementType, "e");

            var graphTraverseCall = Expression.Call(
                typeof(SharpCoreDBDbFunctionsExtensions),
                nameof(SharpCoreDBDbFunctionsExtensions.GraphTraverse),
                Type.EmptyTypes,
                node.Arguments[1],
                node.Arguments[2],
                node.Arguments[3],
                node.Arguments[4]);

            var selector = Expression.Lambda(graphTraverseCall, parameter);
            var selectMethod = _selectMethod.MakeGenericMethod(elementType, typeof(long));

            return Expression.Call(null, selectMethod, source, selector);
        }
    }
}
