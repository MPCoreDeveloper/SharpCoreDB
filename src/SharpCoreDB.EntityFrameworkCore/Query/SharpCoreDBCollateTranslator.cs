using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using SharpCoreDB.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.Interfaces;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Translates EF.Functions.Collate() calls to COLLATE SQL clauses.
/// ✅ EF Core COLLATE Phase 3: Enables query-level collation override.
/// </summary>
/// <example>
/// <code>
/// // Query with explicit collation
/// var users = context.Users
///     .Where(u => EF.Functions.Collate(u.Name, "NOCASE") == "alice")
///     .ToList();
/// </code>
/// </example>
public class SharpCoreDBCollateTranslator : IMethodCallTranslator
{
    private static readonly MethodInfo _collateMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(nameof(SharpCoreDBDbFunctionsExtensions.Collate), [typeof(DbFunctions), typeof(string), typeof(string)]);

    private readonly ISqlExpressionFactory _sqlExpressionFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBCollateTranslator"/> class.
    /// </summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    public SharpCoreDBCollateTranslator(ISqlExpressionFactory sqlExpressionFactory)
    {
        _sqlExpressionFactory = sqlExpressionFactory;
    }

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method != _collateMethod || arguments.Count != 3)
        {
            return null;
        }

        // arguments[0] is DbFunctions (ignored)
        // arguments[1] is the string expression
        // arguments[2] is the collation name (should be a constant)

        var stringExpression = arguments[1];
        var collationExpression = arguments[2];

        var mappedOperand = _sqlExpressionFactory.ApplyDefaultTypeMapping(stringExpression);

        // Extract collation name from constant expression
        if (collationExpression is SqlConstantExpression { Value: string collationName })
        {
            // Create a CollateExpression with proper type mapping
            var collate = new CollateExpression(mappedOperand, collationName);
            return _sqlExpressionFactory.ApplyTypeMapping(collate, mappedOperand.TypeMapping);
        }

        // If collation is not a constant, we can't translate it
        return null;
    }
}

/// <summary>
/// Extension methods for SharpCoreDB-specific database functions.
/// ✅ EF Core COLLATE Phase 3: Provides EF.Functions.Collate() for query-level collation.
/// </summary>
public static class SharpCoreDBDbFunctionsExtensions
{
    /// <summary>
    /// Applies a collation to a string expression for comparison.
    /// ✅ EF Core COLLATE Phase 3: Translates to COLLATE clause in SQL.
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="value">The string value to apply collation to.</param>
    /// <param name="collation">The collation name (NOCASE, BINARY, RTRIM).</param>
    /// <returns>The string with collation applied.</returns>
    /// <example>
    /// <code>
    /// // Case-insensitive search
    /// var users = context.Users
    ///     .Where(u => EF.Functions.Collate(u.Name, "NOCASE") == "alice")
    ///     .ToList();
    /// 
    /// // Generates: SELECT * FROM Users WHERE Name COLLATE NOCASE = 'alice'
    /// </code>
    /// </example>
    public static string Collate(
        this DbFunctions _,
        string value,
        string collation)
    {
        // This method is never executed - it's translated to SQL by SharpCoreDBCollateTranslator
        throw new InvalidOperationException(
            $"{nameof(Collate)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Issue #946: the distance between two vectors, translated by <see cref="SharpCoreDBVectorDistanceTranslator"/> to
    /// the engine's <c>VEC_DISTANCE_COSINE</c>, <c>VEC_DISTANCE_L2</c> or <c>VEC_DISTANCE_DOT</c>.
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="metric">The distance metric: <c>cosine</c>, <c>l2</c> or <c>dot</c>.</param>
    /// <param name="left">The first vector.</param>
    /// <param name="right">The second vector.</param>
    /// <returns>The distance; smaller is closer for cosine and l2.</returns>
    [Experimental(SharpCoreDBDiagnostics.ExperimentalVectorApi)]
    public static double VectorDistance(
        this DbFunctions functions,
        string metric,
        float[] left,
        float[] right)
    {
        throw new InvalidOperationException(
            $"{nameof(VectorDistance)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Issue #948: truncates a date/time value to the given part, the counterpart of EF Core 11's SQL Server
    /// <c>EF.Functions.DateTrunc</c> (EF Core 11.0.1 ships no such method for a relational provider). Translated to
    /// the engine's <c>strftime</c> by <see cref="SharpCoreDBDateTruncTranslator"/>: <c>year</c>, <c>month</c>,
    /// <c>day</c>, <c>hour</c>, <c>minute</c> and <c>second</c> translate; any other part raises a named
    /// "not supported by SharpCoreDB" error rather than emitting SQL the engine cannot run.
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="part">The part to truncate to (<c>year</c>, <c>month</c>, <c>day</c>, <c>hour</c>, <c>minute</c>, <c>second</c>).</param>
    /// <param name="value">The date/time value to truncate.</param>
    /// <returns>The truncated date/time.</returns>
    /// <example>
    /// <code>
    /// // The first day of every instant's month
    /// context.Rows.Where(r =&gt; EF.Functions.DateTrunc("month", r.At) == new DateTime(2026, 6, 1));
    /// </code>
    /// </example>
    public static DateTime DateTrunc(
        this DbFunctions _,
        string part,
        DateTime value)
    {
        // This method is never executed - it's translated to SQL by SharpCoreDBDateTruncTranslator
        throw new InvalidOperationException(
            $"{nameof(DateTrunc)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Issue #948: the <see cref="DateTimeOffset"/> a date/time denotes in UTC, translated by
    /// <see cref="SharpCoreDBDateTimeMethodCallTranslator"/> to the engine's <c>strftime</c>. The query preprocessor
    /// rewrites <c>new DateTimeOffset(dateTime)</c> and <c>new DateTimeOffset(dateTime, offset)</c> into this call:
    /// EF Core 11.0.1 never offers a constructor to a provider's <c>IMethodCallTranslator</c>, so the constructor a
    /// predicate contains would otherwise be refused ("could not be translated").
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="value">The date/time, read as UTC (this provider stores UTC).</param>
    /// <returns>The same instant as a <see cref="DateTimeOffset"/> with a zero offset.</returns>
    public static DateTimeOffset MakeDateTimeOffset(this DbFunctions functions, DateTime value)
    {
        throw new InvalidOperationException(
            $"{nameof(MakeDateTimeOffset)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Issue #948: the instant the clock face <paramref name="value"/> at <paramref name="offset"/> denotes
    /// (<c>value - offset</c>), the translation of <c>new DateTimeOffset(dateTime, offset)</c>.
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="value">The clock face at <paramref name="offset"/>.</param>
    /// <param name="offset">The offset the clock face was read at.</param>
    /// <returns>The same instant as a <see cref="DateTimeOffset"/> with a zero offset.</returns>
    public static DateTimeOffset MakeDateTimeOffset(this DbFunctions functions, DateTime value, TimeSpan offset)
    {
        throw new InvalidOperationException(
            $"{nameof(MakeDateTimeOffset)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Issue #1078: whether the JSON search value is one of the nodes the JSON path selects — the counterpart of EF Core
    /// 11's SQL Server <c>EF.Functions.JsonContains</c> (EF Core 11.0.1 ships no such method in the relational base, so
    /// the provider carries its own, as it did for <c>DateTrunc</c>). Translated by
    /// <see cref="SharpCoreDBJsonMethodCallTranslator"/> to the engine's <c>JSON_CONTAINS(doc, search[, path[, mode]])</c>
    /// — a T-SQL profile spelling (SQL Server 2025, issue #1051) that the engine answers only while the connection runs
    /// <c>Dialect=TSql</c>. On any other dialect the translation is refused by name instead of emitting SQL the engine
    /// cannot run.
    /// </summary>
    /// <param name="functions">The DbFunctions instance.</param>
    /// <param name="json">The JSON document.</param>
    /// <param name="searchValue">The value to look for; its SQL type decides which JSON nodes it can match.</param>
    /// <param name="path">The JSON path the search is restricted to (a wildcard names the elements to search).</param>
    /// <param name="searchMode">The search mode: <c>1</c> compares strings as a <c>LIKE</c> pattern.</param>
    /// <returns><c>1</c> when the search value is found, <c>0</c> when it is not, <c>NULL</c> when the path selects nothing.</returns>
    /// <example>
    /// <code>
    /// // A connection whose connection string carries Dialect=TSql
    /// context.Docs.Where(d =&gt; EF.Functions.JsonContains(d.Doc, "x", "$.tags[*]") == 1);
    /// </code>
    /// </example>
    [Experimental(SharpCoreDBDiagnostics.ExperimentalJsonApi)]
    public static int JsonContains(
        this DbFunctions functions,
        object json,
        object searchValue,
        string? path = null,
        int? searchMode = null)
    {
        throw new InvalidOperationException(
            $"{nameof(JsonContains)} is a database function and can only be used in LINQ to Entities queries.");
    }

    /// <summary>
    /// Translates to GRAPH_TRAVERSE(startNodeId, relationshipColumn, maxDepth, strategy).
    /// </summary>
    /// <param name="startNodeId">Starting node ID.</param>
    /// <param name="relationshipColumn">ROWREF column name.</param>
    /// <param name="maxDepth">Maximum traversal depth.</param>
    /// <param name="strategy">Traversal strategy.</param>
    /// <returns>Traversal result row ID.</returns>
    [DbFunction("GRAPH_TRAVERSE", IsBuiltIn = true)]
    public static long GraphTraverse(
        long startNodeId,
        string relationshipColumn,
        int maxDepth,
        GraphTraversalStrategy strategy)
    {
        throw new InvalidOperationException(
            $"{nameof(GraphTraverse)} is a database function and can only be used in LINQ to Entities queries.");
    }
}
