// <copyright file="SharpCoreDBByteArrayMethodCallTranslator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using System.Reflection;

/// <summary>
/// Issue #948: the EF Core 11 collection predicate over a BLOB column. <c>b.Data.Any()</c> on a <c>byte[]</c> is not
/// translated by EF Core 11.0.1's relational translator (SQLite's provider carries its own), so it becomes the
/// engine's own test for a non-empty blob: <c>LENGTH(b.Data) &gt; 0</c> (the engine's <c>LENGTH</c> answers the byte
/// count of a BLOB and the character count of text, like SQLite's <c>length()</c>).
/// </summary>
public sealed class SharpCoreDBByteArrayMethodCallTranslator(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslator
{
    /// <summary>The engine's one integer type: <c>LENGTH</c> answers an <c>Int64</c>.</summary>
    private static readonly RelationalTypeMapping _longMapping = new LongTypeMapping("INTEGER");

    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        if (method.Name != nameof(Enumerable.Any) ||
            method.DeclaringType != typeof(Enumerable) ||
            arguments.Count != 1 ||
            !method.IsGenericMethod ||
            method.GetGenericArguments()[0] != typeof(byte) ||
            arguments[0].Type != typeof(byte[]))
        {
            return null;
        }

        var length = _sqlExpressionFactory.Function(
            "LENGTH",
            [arguments[0]],
            nullable: true,
            argumentsPropagateNullability: [true],
            typeof(long),
            _longMapping);

        return _sqlExpressionFactory.GreaterThan(length, _sqlExpressionFactory.Constant(0L, _longMapping));
    }
}
