// <copyright file="SharpCoreDBParseMethodCallTranslator.cs" company="MPCoreDeveloper">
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
/// Issue #948: EF Core 11's <c>Parse</c>-method translation (SQL Server's <c>Translation of Parse methods</c>).
/// <c>int.Parse(e.Code) &gt; 5</c> becomes <c>CAST(e.Code AS INTEGER) &gt; 5</c>. Every integral target casts to the
/// engine's one integer type (<c>INTEGER</c>, SQLite's 64-bit integer), <see cref="decimal"/> to <c>DECIMAL</c> and
/// <see cref="double"/>/<see cref="float"/> to <c>REAL</c>. The engine's <c>CAST</c> follows SQLite: text that is not a
/// number converts to 0 instead of raising (pinned in the matrix row for this issue).
/// </summary>
public sealed class SharpCoreDBParseMethodCallTranslator(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslator
{
    /// <summary>
    /// The numeric targets of the <c>Parse(string)</c> family, with the store type the engine's <c>CAST</c> is given.
    /// The mapping's CLR type is the model type EF reads the result as, the store type is the cast target.
    /// </summary>
    private static readonly Dictionary<Type, RelationalTypeMapping> _targets = new()
    {
        [typeof(sbyte)] = new SByteTypeMapping("INTEGER"),
        [typeof(byte)] = new ByteTypeMapping("INTEGER"),
        [typeof(short)] = new ShortTypeMapping("INTEGER"),
        [typeof(ushort)] = new UShortTypeMapping("INTEGER"),
        [typeof(int)] = new IntTypeMapping("INTEGER"),
        [typeof(uint)] = new UIntTypeMapping("INTEGER"),
        [typeof(long)] = new LongTypeMapping("INTEGER"),
        [typeof(ulong)] = new ULongTypeMapping("INTEGER"),
        [typeof(decimal)] = new DecimalTypeMapping("DECIMAL"),
        [typeof(double)] = new DoubleTypeMapping("REAL"),
        [typeof(float)] = new FloatTypeMapping("REAL"),
    };

    private readonly ISqlExpressionFactory _sqlExpressionFactory = sqlExpressionFactory
        ?? throw new ArgumentNullException(nameof(sqlExpressionFactory));

    /// <inheritdoc />
    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger)
    {
        // Only the static Parse overloads of the numeric types: Parse(string) and Parse(string, IFormatProvider). A
        // style or culture argument has no counterpart in the engine's CAST, so overloads carrying one stay refused
        // rather than silently parsed with a rule the user did not ask for.
        if (method.Name != "Parse" || method.DeclaringType is null ||
            !_targets.TryGetValue(method.DeclaringType, out var mapping) ||
            method.GetParameters().Length is < 1 or > 2 ||
            arguments.Count != method.GetParameters().Length ||
            arguments[0].Type != typeof(string))
        {
            return null;
        }

        var text = _sqlExpressionFactory.ApplyDefaultTypeMapping(arguments[0]);
        return _sqlExpressionFactory.Convert(text, mapping.ClrType, mapping);
    }
}
