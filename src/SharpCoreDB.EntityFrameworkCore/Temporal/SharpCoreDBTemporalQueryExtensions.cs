using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using SharpCoreDB.EntityFrameworkCore;
using System.Linq.Expressions;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Temporal query operators for the SharpCoreDB EF Core provider (issue #802): <c>TemporalAll()</c> returns the
/// current rows together with every closed version from the entity's <c>&lt;table&gt;_History</c> table, and
/// <c>TemporalAsOf(pointInTime)</c> returns only the versions whose period contains that point in time.
/// <para>
/// Apply them on a query root (<c>context.Products.TemporalAll()</c>); the result composes further with LINQ
/// (<c>Where</c>, <c>OrderBy</c>, projections). The history rows are combined with the current rows through EF's own
/// <c>Concat</c> translation, and the period predicate of <c>TemporalAsOf</c> is a regular LINQ filter over the
/// period properties — the stored period text uses the round-trip ISO-8601 shape of the entity's DateTime converter,
/// so its lexical order is the time order.
/// </para>
/// </summary>
public static class SharpCoreDBTemporalQueryExtensions
{
    /// <summary>
    /// Returns the current rows of <typeparamref name="TEntity"/> together with all historical versions.
    /// </summary>
    /// <typeparam name="TEntity">The temporal entity type.</typeparam>
    /// <param name="source">The entity query root.</param>
    /// <returns>The union of current and historical rows.</returns>
    public static IQueryable<TEntity> TemporalAll<TEntity>(this IQueryable<TEntity> source)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var (tableName, _, _) = ResolveTemporalEntity(source);
        var set = RequireDbSet(source);
        var historySql = $"SELECT * FROM {tableName}" + SharpCoreDBTemporalPropertyExtensions.HistoryTableSuffix;
        // tableName comes from the EF model metadata (GetTableName), not from user input.
        return set.Concat(set.FromSqlRaw(historySql)); // NOSONAR
    }

    /// <summary>
    /// Returns the rows of <typeparamref name="TEntity"/> that were valid at <paramref name="pointInTime"/>.
    /// </summary>
    /// <typeparam name="TEntity">The temporal entity type.</typeparam>
    /// <param name="source">The entity query root.</param>
    /// <param name="pointInTime">The point in time (UTC; a local or unspecified value is treated as UTC).</param>
    /// <returns>The rows whose period contains the point in time.</returns>
    public static IQueryable<TEntity> TemporalAsOf<TEntity>(this IQueryable<TEntity> source, DateTime pointInTime)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        var (_, startProperty, endProperty) = ResolveTemporalEntity(source);
        var point = Expression.Constant(pointInTime, typeof(DateTime));
        var parameter = Expression.Parameter(typeof(TEntity), "e");
        var entity = Expression.Convert(parameter, typeof(object));
        var start = Expression.Call(
            typeof(EF), nameof(EF.Property), [typeof(DateTime)], entity, Expression.Constant(startProperty));
        var end = Expression.Call(
            typeof(EF), nameof(EF.Property), [typeof(DateTime)], entity, Expression.Constant(endProperty));
        var predicate = Expression.Lambda<Func<TEntity, bool>>(
            Expression.AndAlso(Expression.LessThanOrEqual(start, point), Expression.GreaterThan(end, point)), parameter);
        return TemporalAll(source).Where(predicate);
    }

    private static DbSet<TEntity> RequireDbSet<TEntity>(IQueryable<TEntity> source)
        where TEntity : class =>
        source as DbSet<TEntity>
        ?? throw new InvalidOperationException(
            "TemporalAll()/TemporalAsOf() must be applied to the entity's DbSet query root " +
            "(for example context.Products.TemporalAll()), not to an already composed query.");

    private static (string TableName, string StartProperty, string EndProperty) ResolveTemporalEntity<TEntity>(
        IQueryable<TEntity> source)
        where TEntity : class
    {
        var context = ((IInfrastructure<IServiceProvider>)source).GetService<ICurrentDbContext>().Context;
        var entityType = context.Model.FindEntityType(typeof(TEntity))
            ?? throw new InvalidOperationException(
                $"The entity type '{typeof(TEntity).Name}' is not part of the model.");
        if (entityType.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation)?.Value is not true)
        {
            throw new InvalidOperationException(
                $"The entity type '{typeof(TEntity).Name}' is not temporal: map its period columns with " +
                "HasPeriodStart()/HasPeriodEnd() first.");
        }

        var tableName = entityType.GetTableName()
            ?? throw new InvalidOperationException($"The entity type '{typeof(TEntity).Name}' has no table name.");
        var startProperty = FindPeriodProperty(entityType, SharpCoreDBTemporalPropertyExtensions.PeriodStart)
            ?? throw new InvalidOperationException($"The temporal entity '{typeof(TEntity).Name}' has no period start property.");
        var endProperty = FindPeriodProperty(entityType, SharpCoreDBTemporalPropertyExtensions.PeriodEnd)
            ?? throw new InvalidOperationException($"The temporal entity '{typeof(TEntity).Name}' has no period end property.");
        return (tableName, startProperty, endProperty);
    }

    private static string? FindPeriodProperty(IEntityType entityType, string period) =>
        entityType.EnumerateFlattenedProperties().Cast<IProperty>()
            .FirstOrDefault(property => string.Equals(
                property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value as string,
                period,
                StringComparison.Ordinal))
            ?.Name;
}
