// <copyright file="SharpCoreDBVectorDistanceTranslator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using System;
using System.Collections.Generic;
using System.Reflection;

// Issue #1035: the provider's own plumbing of the experimental vector API (SCDB9105) - the opt-in warning is for the
// consumer, not for the translator that implements it.
#pragma warning disable SCDB9105

/// <summary>
/// Issue #946 (spec 014 FR-3): translates <c>EF.Functions.VectorDistance(metric, a, b)</c> into the engine's
/// <c>VEC_DISTANCE_COSINE</c>, <c>VEC_DISTANCE_L2</c> or <c>VEC_DISTANCE_DOT</c>; an unknown metric is refused by name.
/// </summary>
public class SharpCoreDBVectorDistanceTranslator : IMethodCallTranslator
{
    private static readonly MethodInfo _vectorDistanceMethod = typeof(SharpCoreDBDbFunctionsExtensions)
        .GetRuntimeMethod(
            nameof(SharpCoreDBDbFunctionsExtensions.VectorDistance),
            [typeof(DbFunctions), typeof(string), typeof(float[]), typeof(float[])]);

    private readonly ISqlExpressionFactory _sqlExpressionFactory;

    /// <summary>Initializes a new instance of the <see cref="SharpCoreDBVectorDistanceTranslator"/> class.</summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    public SharpCoreDBVectorDistanceTranslator(ISqlExpressionFactory sqlExpressionFactory)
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
        if (method != _vectorDistanceMethod || arguments.Count != 4)
        {
            return null;
        }

        // arguments[0] is DbFunctions (ignored), [1] the metric, [2] and [3] the two vectors.
        if (arguments[1] is not SqlConstantExpression { Value: string metric })
        {
            throw new InvalidOperationException(
                "VectorDistance needs a constant metric ('cosine', 'l2' or 'dot').");
        }

        string function = metric.ToLowerInvariant() switch
        {
            "cosine" => "VEC_DISTANCE_COSINE",
            "l2" => "VEC_DISTANCE_L2",
            "dot" => "VEC_DISTANCE_DOT",
            _ => throw new InvalidOperationException(
                $"Unknown vector distance metric '{metric}'. Use 'cosine', 'l2' or 'dot'."),
        };

        return _sqlExpressionFactory.Function(
            function,
            [arguments[2], arguments[3]],
            nullable: true,
            argumentsPropagateNullability: [true, true],
            typeof(double));
    }
}
