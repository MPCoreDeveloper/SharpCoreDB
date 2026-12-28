using Microsoft.EntityFrameworkCore.Query;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Plugin that registers SharpCoreDB-specific method call translators with the EF Core query pipeline.
/// Enables LINQ methods like <c>string.Contains()</c>, <c>StartsWith()</c>, <c>EF.Functions.Like()</c>
/// to translate into SharpCoreDB SQL expressions.
/// ✅ EF Core COLLATE Phase 6: Registered SharpCoreDBCollateTranslator for EF.Functions.Collate().
/// ✅ GraphRAG Phase 2: Registered GraphTraversalMethodCallTranslator for graph traversal queries.
/// Issue #948: the Parse family (<c>CAST</c>), the DateTimeOffset method translations (<c>ToOffset</c>,
/// <c>new DateTimeOffset(…)</c>), <c>EF.Functions.DateTrunc</c> and <c>byte[].Any()</c>.
/// </summary>
public class SharpCoreDBMethodCallTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslatorPlugin
{
    private readonly IMethodCallTranslator[] _translators =
    [
        new SharpCoreDBStringMethodCallTranslator(sqlExpressionFactory),
        new SharpCoreDBCollateTranslator(sqlExpressionFactory),
        new SharpCoreDBVectorDistanceTranslator(sqlExpressionFactory),
        new GraphTraversalMethodCallTranslator(sqlExpressionFactory),
        new SharpCoreDBParseMethodCallTranslator(sqlExpressionFactory),
        new SharpCoreDBDateTimeMethodCallTranslator(sqlExpressionFactory),
        new SharpCoreDBDateTruncTranslator(sqlExpressionFactory),
        new SharpCoreDBByteArrayMethodCallTranslator(sqlExpressionFactory)
    ];

    /// <inheritdoc />
    public IEnumerable<IMethodCallTranslator> Translators => _translators;
}
