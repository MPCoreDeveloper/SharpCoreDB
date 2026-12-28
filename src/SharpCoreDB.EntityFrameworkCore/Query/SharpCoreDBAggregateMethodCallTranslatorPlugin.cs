using Microsoft.EntityFrameworkCore.Query;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Plugin that registers SharpCoreDB's aggregate method call translators with the EF Core query pipeline
/// (issue #949: <c>string.Join</c>/<c>string.Concat</c> over a grouping, ordered and unordered).
/// </summary>
public class SharpCoreDBAggregateMethodCallTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IAggregateMethodCallTranslatorPlugin
{
    private readonly IAggregateMethodCallTranslator[] _translators =
    [
        new SharpCoreDBStringAggregateMethodCallTranslator(sqlExpressionFactory),
    ];

    /// <inheritdoc />
    public IEnumerable<IAggregateMethodCallTranslator> Translators => _translators;
}
