namespace Microsoft.EntityFrameworkCore.Metadata.Builders;

using SharpCoreDB.EntityFrameworkCore.Temporal;
using System.Linq.Expressions;

/// <summary>
/// Strongly typed <see cref="TemporalTableBuilder"/> (issue #947): the period columns are named with lambdas over the
/// entity type, as in
/// <c>b.IsTemporal(t =&gt; { t.HasPeriodStart(e =&gt; e.PeriodStart); t.HasPeriodEnd(e =&gt; e.PeriodEnd); })</c>.
/// <para>
/// The property is mapped as a regular CLR property: the model customizer makes it <c>ValueGenerated.OnAddOrUpdate</c>,
/// keeps it out of INSERT/UPDATE and the DDL creates the <c>&lt;table&gt;_History</c> table, so the period property can
/// be ordered by and projected in LINQ, including over <c>TemporalAll()</c>/<c>TemporalAsOf(…)</c>.
/// </para>
/// </summary>
/// <typeparam name="TEntity">The entity type mapped to the temporal table.</typeparam>
public class TemporalTableBuilder<TEntity> : TemporalTableBuilder
    where TEntity : class
{
    private readonly TableBuilder<TEntity> _tableBuilder;

    /// <summary>
    /// Initializes a new instance of the <see cref="TemporalTableBuilder{TEntity}"/> class.
    /// </summary>
    /// <param name="tableBuilder">The relational table builder of the entity's table.</param>
    public TemporalTableBuilder(TableBuilder<TEntity> tableBuilder)
        : base(tableBuilder)
    {
        ArgumentNullException.ThrowIfNull(tableBuilder);
        _tableBuilder = tableBuilder;
    }

    /// <summary>
    /// Maps the property selected by <paramref name="propertyExpression"/> to the period start column of the temporal
    /// table (issue #947).
    /// </summary>
    /// <param name="propertyExpression">The period start property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodStart(
        Expression<Func<TEntity, DateTime>> propertyExpression) =>
        Mark(propertyExpression, SharpCoreDBTemporalPropertyExtensions.PeriodStart);

    /// <summary>
    /// Maps the <see cref="DateTimeOffset"/> property selected by <paramref name="propertyExpression"/> to the period
    /// start column of the temporal table (issue #947).
    /// </summary>
    /// <param name="propertyExpression">The period start property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodStart(
        Expression<Func<TEntity, DateTimeOffset>> propertyExpression) =>
        Mark(propertyExpression, SharpCoreDBTemporalPropertyExtensions.PeriodStart);

    /// <summary>
    /// Maps the property selected by <paramref name="propertyExpression"/> to the period end column of the temporal
    /// table (issue #947).
    /// </summary>
    /// <param name="propertyExpression">The period end property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodEnd(Expression<Func<TEntity, DateTime>> propertyExpression) =>
        Mark(propertyExpression, SharpCoreDBTemporalPropertyExtensions.PeriodEnd);

    /// <summary>
    /// Maps the <see cref="DateTimeOffset"/> property selected by <paramref name="propertyExpression"/> to the period
    /// end column of the temporal table (issue #947).
    /// </summary>
    /// <param name="propertyExpression">The period end property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodEnd(
        Expression<Func<TEntity, DateTimeOffset>> propertyExpression) =>
        Mark(propertyExpression, SharpCoreDBTemporalPropertyExtensions.PeriodEnd);

    private TemporalPeriodPropertyBuilder Mark<TProperty>(
        Expression<Func<TEntity, TProperty>> propertyExpression,
        string period)
    {
        ArgumentNullException.ThrowIfNull(propertyExpression);
        return SharpCoreDBTemporalPeriodConfiguration.Mark(
            _tableBuilder.Metadata,
            PropertyName(propertyExpression),
            period);
    }

    /// <summary>
    /// The name of the entity property a period lambda selects (<c>e =&gt; e.PeriodStart</c>, issue #947).
    /// </summary>
    /// <param name="propertyExpression">The property access lambda.</param>
    /// <returns>The property name.</returns>
    private static string PropertyName(LambdaExpression propertyExpression) => propertyExpression.Body switch
    {
        MemberExpression { Member: { } member } => member.Name,
        _ => throw new InvalidOperationException(
            "HasPeriodStart/HasPeriodEnd expect a property access expression such as e => e.PeriodStart."),
    };
}
