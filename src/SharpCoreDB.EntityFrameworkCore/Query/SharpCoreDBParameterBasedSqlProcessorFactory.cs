using Microsoft.EntityFrameworkCore.Query;

namespace SharpCoreDB.EntityFrameworkCore.Query;

/// <summary>
/// Creates <see cref="SharpCoreDBParameterBasedSqlProcessor"/> instances for the SharpCoreDB query pipeline
/// (issue #949: the ordered string aggregate needs the provider's own nullability processor).
/// </summary>
public class SharpCoreDBParameterBasedSqlProcessorFactory(RelationalParameterBasedSqlProcessorDependencies dependencies)
    : IRelationalParameterBasedSqlProcessorFactory
{
    private readonly RelationalParameterBasedSqlProcessorDependencies _dependencies = dependencies;

    /// <inheritdoc />
    public virtual RelationalParameterBasedSqlProcessor Create(RelationalParameterBasedSqlProcessorParameters parameters)
        => new SharpCoreDBParameterBasedSqlProcessor(_dependencies, parameters);
}
