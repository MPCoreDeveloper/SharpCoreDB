// <copyright file="SharpCoreDBJsonMethodCallTranslator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using SharpCoreDB.Services;
using System.Reflection;

// Issue #1078: JsonContains is the provider's own extension of the SQL Server 2025 spelling (EF Core 11.0.1 ships no
// such method in the relational base) and it is experimental - the opt-in warning is for the consumer, not for the
// translator that implements it.
#pragma warning disable SCDB9106

/// <summary>
/// Issue #1078: the SQL/JSON function translations EF Core 11's relational base unlocks for a provider.
/// <list type="bullet">
/// <item><description>
/// <c>EF.Functions.JsonPathExists(json, path)</c> — EF Core 11.0.1's own <see cref="RelationalDbFunctionsExtensions"/>
/// method (the SQL Server provider translates it to <c>JSON_PATH_EXISTS</c>) — becomes the engine's ANSI SQL:2023
/// <c>JSON_EXISTS(doc, path)</c> (issue #958), which the engine answers on every dialect profile and which follows the
/// standard's <c>FALSE ON ERROR</c> default: a malformed document answers 0 rather than raising, where SQL Server
/// raises. The engine answers <c>1</c>/<c>0</c> and treats a non-zero number as true in a <c>WHERE</c>, so the call is
/// the predicate itself.
/// </description></item>
/// <item><description>
/// <c>EF.Functions.JsonContains(json, search[, path[, mode]])</c> — the provider's own spelling of EF Core 11's
/// experimental SQL Server API (the engine function of issue #1051) — becomes
/// <c>JSON_CONTAINS(doc, search[, path[, mode]])</c>. The engine surfaces <c>JSON_CONTAINS</c> only under the T-SQL
/// dialect profile (spec 015, tier 3a: under <c>Native</c>/<c>Sqlite</c>/<c>Postgres</c> the spelling stays invalid),
/// so the translation is offered exactly when the connection string says <c>Dialect=TSql</c> and refused by name
/// otherwise — never emitted as SQL the engine would reject with its generic "WHERE predicate is not supported" text.
/// </description></item>
/// </list>
/// </summary>
public sealed class SharpCoreDBJsonMethodCallTranslator : IMethodCallTranslator
{
    /// <summary>
    /// <c>EF.Functions.JsonPathExists(object json, string path)</c> of EF Core 11's relational base — the API a
    /// consumer writes without any SharpCoreDB reference.
    /// </summary>
    private static readonly MethodInfo _jsonPathExistsMethod = typeof(RelationalDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(RelationalDbFunctionsExtensions.JsonPathExists),
            [typeof(DbFunctions), typeof(object), typeof(string)])!;

    /// <summary>The provider's <c>EF.Functions.JsonContains(…)</c> (this assembly's extension).</summary>
    private static readonly MethodInfo _jsonContainsMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.JsonContains),
            [typeof(DbFunctions), typeof(object), typeof(object), typeof(string), typeof(int?)])!;

    /// <summary>The engine answers <c>JSON_EXISTS</c> as <c>1</c>/<c>0</c>; EF reads it as a boolean.</summary>
    private static readonly RelationalTypeMapping _boolMapping = new BoolTypeMapping("BOOLEAN");

    /// <summary>The engine's one integer type: <c>JSON_CONTAINS</c> answers <c>1</c>, <c>0</c> or <c>NULL</c>.</summary>
    private static readonly RelationalTypeMapping _intMapping = new IntTypeMapping("INTEGER");

    private readonly ISqlExpressionFactory _sqlExpressionFactory;
    private readonly SqlDialectKind _dialect;

    /// <summary>Initializes a new instance of the <see cref="SharpCoreDBJsonMethodCallTranslator"/> class.</summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    /// <param name="contextOptions">
    /// The context's options, when the provider has them: the SQL/JSON spellings the engine accepts depend on the
    /// connection string's <c>Dialect</c> (spec 015), which is part of the options the service provider was built from.
    /// </param>
    public SharpCoreDBJsonMethodCallTranslator(
        ISqlExpressionFactory sqlExpressionFactory,
        IDbContextOptions? contextOptions = null)
    {
        _sqlExpressionFactory = sqlExpressionFactory
            ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));
        _dialect = DialectOf(contextOptions);
    }

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method == _jsonPathExistsMethod && arguments.Count == 3)
        {
            // arguments[0] is DbFunctions (ignored), [1] the JSON document, [2] the path. Neither a NULL document nor
            // a malformed one raises: the engine's ANSI JSON_EXISTS answers 0 (FALSE ON ERROR), which is why the call
            // is not null-propagating.
            return _sqlExpressionFactory.Function(
                "JSON_EXISTS",
                [arguments[1], arguments[2]],
                nullable: false,
                argumentsPropagateNullability: [false, false],
                typeof(bool),
                _boolMapping);
        }

        if (method == _jsonContainsMethod && arguments.Count == 5)
        {
            return TranslateJsonContains(arguments);
        }

        return null;
    }

    /// <summary>
    /// Translates <c>EF.Functions.JsonContains(json, search[, path[, mode]])</c> to the engine's
    /// <c>JSON_CONTAINS</c>, or refuses it by name on a dialect profile that does not have the spelling.
    /// </summary>
    /// <param name="arguments">The call's arguments (the <see cref="DbFunctions"/> instance first).</param>
    /// <returns>The <c>JSON_CONTAINS</c> call.</returns>
    /// <exception cref="NotSupportedException">The connection does not run the T-SQL dialect profile.</exception>
    private SqlExpression TranslateJsonContains(IReadOnlyList<SqlExpression> arguments)
    {
        if (_dialect != SqlDialectKind.TSql)
        {
            throw new NotSupportedException(
                "EF.Functions.JsonContains is not supported by SharpCoreDB on this connection: JSON_CONTAINS is a " +
                "T-SQL profile spelling (SQL Server 2025) and the engine answers it only while the connection runs " +
                "Dialect=TSql, whereas the Native SQL/JSON surface has no containment function. Add Dialect=TSql to " +
                "the connection string, or test the JSON path with EF.Functions.JsonPathExists.");
        }

        // arguments[0] is DbFunctions (ignored), [1] the document, [2] the search value, [3] the path, [4] the search
        // mode. The two trailing arguments are optional: a caller who left them out hands over constant NULLs, and the
        // engine's JSON_CONTAINS takes them only when they were written (its 2-argument form answers NULL, as SQL
        // Server 2025 does).
        var call = new List<SqlExpression> { arguments[1], arguments[2] };
        var propagate = new List<bool> { true, true };
        for (var i = 3; i < arguments.Count; i++)
        {
            call.Add(arguments[i]);
            propagate.Add(false);
        }

        while (call.Count > 2 && call[^1] is SqlConstantExpression { Value: null })
        {
            call.RemoveAt(call.Count - 1);
            propagate.RemoveAt(propagate.Count - 1);
        }

        return _sqlExpressionFactory.Function(
            "JSON_CONTAINS",
            call,
            nullable: true,
            argumentsPropagateNullability: propagate,
            typeof(int),
            _intMapping);
    }

    /// <summary>
    /// The dialect profile the context's connection string selects, <see cref="SqlDialectKind.Native"/> when the
    /// provider was given no options to read.
    /// </summary>
    /// <param name="contextOptions">The context's options, when there are any.</param>
    /// <returns>The dialect profile.</returns>
    private static SqlDialectKind DialectOf(IDbContextOptions? contextOptions)
    {
        if (contextOptions?.FindExtension<SharpCoreDBOptionsExtension>()?.ConnectionString
            is not { Length: > 0 } connectionString)
        {
            return SqlDialectKind.Native;
        }

        try
        {
            return new ConnectionStringBuilder(connectionString).Dialect;
        }
        catch (ArgumentException)
        {
            // An unparsable connection string is the connection's error to report, not the translator's: the engine's
            // failures stay where they are raised.
            return SqlDialectKind.Native;
        }
    }
}
