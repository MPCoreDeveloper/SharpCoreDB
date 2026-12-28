using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System.Reflection;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Translates <c>string.Join(separator, group.Select(x => value))</c> and
/// <c>string.Concat(group.Select(x => value))</c> over a grouping to the engine's string aggregate — the EF Core 11
/// ordered string aggregation (issue #949). The ordered form
/// (<c>g.OrderByDescending(x => x.Id).Select(x => x.Title)</c>) translates to the SQLite 3.44
/// <c>group_concat(value, separator ORDER BY key DESC)</c> spelling the engine now parses, and the whole call is
/// wrapped in <c>COALESCE(…, '')</c> because <c>group_concat</c> answers NULL for a group with no value where
/// <c>string.Join</c> answers <c>""</c>.
/// <para>
/// A shape the engine cannot express is refused — the translator returns <see langword="null"/> so EF Core stops
/// translating the aggregate — rather than emitting SQL the engine would reject at execution time. EF Core 11's
/// SQLite provider refuses a <c>DISTINCT</c> grouping for that reason (SQLite's <c>group_concat</c> then takes a
/// single argument and then cannot carry the separator); the SharpCoreDB engine does answer
/// <c>group_concat(DISTINCT value, separator)</c>, so that shape is translated here.
/// </para>
/// </summary>
public class SharpCoreDBStringAggregateMethodCallTranslator(ISqlExpressionFactory sqlExpressionFactory)
    : IAggregateMethodCallTranslator
{
    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        MethodInfo method,
        EnumerableExpression source,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (source.Selector is not SqlExpression selector || method.DeclaringType != typeof(string))
        {
            return null;
        }

        SqlExpression separator;
        switch (method.Name)
        {
            // string.Concat(group.Select(…)) over strings joins with the empty separator.
            case nameof(string.Concat) when arguments is []:
                separator = _sqlExpressionFactory.Constant(string.Empty, typeof(string));
                break;

            case nameof(string.Join) when arguments is [var joinSeparator]:
                separator = joinSeparator;
                break;

            default:
                return null;
        }

        // group_concat skips NULLs where string.Join treats them as empty strings, so a nullable value column is
        // coalesced first — the same shape EF Core 11's SQLite provider emits.
        var value = selector.Type == typeof(string)
            ? _sqlExpressionFactory.Coalesce(selector, _sqlExpressionFactory.Constant(string.Empty, typeof(string)))
            : selector;

        // A DISTINCT grouping (g.Select(x => x.Title).Distinct()) reads each value once. SQLite's group_concat cannot
        // carry the separator when DISTINCT is used (so EF Core 11's SQLite provider refuses the shape and falls back
        // to APPLY, which SQLite then rejects); the SharpCoreDB engine answers group_concat(DISTINCT value, separator),
        // so the shape is translated here instead of emitting SQL the engine would refuse.
        if (source.IsDistinct)
        {
            value = new DistinctExpression(value);
        }

        // A `.Where(…)` inside the aggregate becomes `group_concat(CASE WHEN predicate THEN value END, separator)`.
        if (source.Predicate is not null)
        {
            if (value is SqlFragmentExpression)
            {
                value = _sqlExpressionFactory.Constant(1);
            }

            value = _sqlExpressionFactory.Case(
                [new CaseWhenClause(source.Predicate, value)],
                elseResult: null);
        }

        var functionArguments = new[]
        {
            value,
            _sqlExpressionFactory.ApplyTypeMapping(separator, value.TypeMapping),
        };

        // With orderings the call is the custom expression that renders them inside the parentheses
        // (group_concat(value, separator ORDER BY key DESC)); without them a plain function call.
        SqlExpression aggregate = source.Orderings.Count == 0
            ? _sqlExpressionFactory.Function(
                "group_concat",
                functionArguments,
                nullable: true,
                argumentsPropagateNullability: [false, false],
                typeof(string))
            : new SharpCoreDBAggregateFunctionExpression(
                "group_concat",
                functionArguments,
                source.Orderings,
                nullable: true,
                argumentsPropagateNullability: [false, false],
                typeof(string),
                selector.TypeMapping);

        // group_concat answers NULL when the group holds no value; string.Join answers the empty string.
        return _sqlExpressionFactory.Coalesce(
            aggregate,
            _sqlExpressionFactory.Constant(string.Empty, typeof(string)),
            selector.TypeMapping);
    }
}
