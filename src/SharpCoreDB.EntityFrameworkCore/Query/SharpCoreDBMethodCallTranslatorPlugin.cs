using Microsoft.EntityFrameworkCore.Infrastructure;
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
/// Issue #1078: the SQL/JSON functions — <c>EF.Functions.JsonPathExists</c> and <c>EF.Functions.JsonContains</c>.
/// </summary>
public class SharpCoreDBMethodCallTranslatorPlugin : IMethodCallTranslatorPlugin
{
    private readonly IMethodCallTranslator[] _translators;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBMethodCallTranslatorPlugin"/> class without the context's
    /// options: the translations that depend on the connection string's dialect profile treat the connection as
    /// <c>Native</c>.
    /// </summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    public SharpCoreDBMethodCallTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory)
        : this(sqlExpressionFactory, contextOptions: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBMethodCallTranslatorPlugin"/> class. This is the
    /// constructor the provider's service provider resolves (it carries the context's options, issue #1078): the
    /// SQL/JSON spelling a translation may emit depends on the connection string's <c>Dialect</c>.
    /// </summary>
    /// <param name="sqlExpressionFactory">The SQL expression factory.</param>
    /// <param name="contextOptions">The context's options, when the provider has them.</param>
    public SharpCoreDBMethodCallTranslatorPlugin(
        ISqlExpressionFactory sqlExpressionFactory,
        IDbContextOptions? contextOptions)
    {
        _translators =
        [
            new SharpCoreDBStringMethodCallTranslator(sqlExpressionFactory),
            new SharpCoreDBCollateTranslator(sqlExpressionFactory),
            new SharpCoreDBVectorDistanceTranslator(sqlExpressionFactory),
            new GraphTraversalMethodCallTranslator(sqlExpressionFactory),
            new SharpCoreDBParseMethodCallTranslator(sqlExpressionFactory),
            new SharpCoreDBDateTimeMethodCallTranslator(sqlExpressionFactory),
            new SharpCoreDBDateTruncTranslator(sqlExpressionFactory),
            new SharpCoreDBByteArrayMethodCallTranslator(sqlExpressionFactory),
            new SharpCoreDBJsonMethodCallTranslator(sqlExpressionFactory, contextOptions)
        ];
    }

    /// <inheritdoc />
    public IEnumerable<IMethodCallTranslator> Translators => _translators;
}
