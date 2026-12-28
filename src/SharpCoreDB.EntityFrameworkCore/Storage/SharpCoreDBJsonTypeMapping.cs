// <copyright file="SharpCoreDBJsonTypeMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Storage;

using Microsoft.EntityFrameworkCore.Storage;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

/// <summary>
/// Issue #1082: a structural type (a complex type mapped with <c>ToJson()</c>) is one column of the engine's declared
/// <c>json</c> type — the column type of issue #957, a <c>TEXT</c> column whose every write the engine validates as
/// JSON (a malformed document is refused with the tier-0 <c>malformed JSON</c> message). EF Core pairs the column
/// with <see cref="JsonTypePlaceholder"/> as its CLR type, which is what tells this mapping apart from a plain
/// <c>TEXT</c> string column; the document itself travels as text, exactly as SQL Server's
/// <c>SqlServerStructuralJsonTypeMapping</c> does.
/// </summary>
public sealed class SharpCoreDBJsonTypeMapping : StructuralJsonTypeMapping
{
    /// <summary>The store type (<c>json</c>) the engine declares and validates.</summary>
    public const string StoreTypeName = "json";

    /// <summary>The reader's string getter — the column is text, whatever its CLR placeholder is.</summary>
    private static readonly MethodInfo GetStringMethod = RelationalTypeMapping.GetDataReaderMethod(typeof(string));

    /// <summary><see cref="CreateUtf8Stream(string)"/>, called from the materializer's expression tree.</summary>
    private static readonly MethodInfo CreateUtf8StreamMethod =
        typeof(SharpCoreDBJsonTypeMapping).GetMethod(nameof(CreateUtf8Stream), [typeof(string)])!;

    /// <summary>Initializes a new instance of the <see cref="SharpCoreDBJsonTypeMapping"/> class.</summary>
    public SharpCoreDBJsonTypeMapping()
        : base(StoreTypeName, typeof(JsonTypePlaceholder), System.Data.DbType.String)
    {
    }

    private SharpCoreDBJsonTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <summary>
    /// The document as the UTF-8 stream the JSON reader walks: EF Core's materializer reads a JSON column with its
    /// <c>Utf8JsonReaderManager</c>, which takes the document as a <see cref="Stream"/>, so the text the engine hands
    /// back is turned into one here.
    /// </summary>
    /// <param name="json">The stored document.</param>
    /// <returns>The document as UTF-8 bytes.</returns>
    public static MemoryStream CreateUtf8Stream(string json) =>
        new(json is null ? [] : Encoding.UTF8.GetBytes(json));

    /// <inheritdoc />
    public override MethodInfo GetDataReaderMethod() => GetStringMethod;

    /// <inheritdoc />
    public override Expression CustomizeDataReaderExpression(Expression expression) =>
        Expression.Call(CreateUtf8StreamMethod, expression);

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new SharpCoreDBJsonTypeMapping(parameters);

    /// <summary>
    /// The document as the quoted text literal the engine reads — the whole JSON document, quotes and brackets
    /// included (an <c>INSERT</c> may carry the document as a constant instead of a parameter).
    /// </summary>
    /// <param name="value">The JSON document.</param>
    /// <returns>The SQL literal.</returns>
    protected override string GenerateNonNullSqlLiteral(object value) =>
        $"'{((string)value).Replace("'", "''", StringComparison.Ordinal)}'";
}
