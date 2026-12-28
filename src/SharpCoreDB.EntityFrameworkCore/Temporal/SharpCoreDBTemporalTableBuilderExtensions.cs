namespace Microsoft.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// The EF Core 11-shaped temporal entry point of the SharpCoreDB provider (issue #947), beside the
/// <c>PropertyBuilder.HasPeriodStart()</c> chain of issue #802:
/// <code>
/// modelBuilder.Entity&lt;Employee&gt;().ToTable("Employees", b =&gt; b.IsTemporal(t =&gt;
/// {
///     t.HasPeriodStart(e =&gt; e.PeriodStart).IsHidden(false);
///     t.HasPeriodEnd(e =&gt; e.PeriodEnd).IsHidden(false);
/// }));
/// </code>
/// The period properties are regular CLR properties of the entity; the calls write the same
/// <c>SharpCoreDB:TemporalPeriod</c> annotations the <c>PropertyBuilder</c> chain writes, so the model customizer
/// completes the temporal entity, the DDL creates the <c>&lt;table&gt;_History</c> table and
/// <c>TemporalAll()</c>/<c>TemporalAsOf(…)</c> read it exactly as for the chained form.
/// </summary>
public static class SharpCoreDBTemporalTableBuilderExtensions
{
    /// <summary>
    /// Configures the entity's table as a temporal table (issue #947) and its period columns.
    /// </summary>
    /// <typeparam name="TEntity">The entity type mapped to the table.</typeparam>
    /// <param name="tableBuilder">The relational table builder of the entity's table.</param>
    /// <param name="buildAction">Configures the period columns with <c>HasPeriodStart</c>/<c>HasPeriodEnd</c>.</param>
    /// <returns>The same table builder, for chaining.</returns>
    public static TableBuilder<TEntity> IsTemporal<TEntity>(
        this TableBuilder<TEntity> tableBuilder,
        Action<TemporalTableBuilder<TEntity>> buildAction)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(tableBuilder);
        ArgumentNullException.ThrowIfNull(buildAction);
        buildAction(new TemporalTableBuilder<TEntity>(tableBuilder));
        return tableBuilder;
    }

    /// <summary>
    /// Configures the entity's table as a temporal table (issue #947) and its period columns, named by property name.
    /// </summary>
    /// <param name="tableBuilder">The relational table builder of the entity's table.</param>
    /// <param name="buildAction">Configures the period columns with <c>HasPeriodStart</c>/<c>HasPeriodEnd</c>.</param>
    /// <returns>The same table builder, for chaining.</returns>
    public static TableBuilder IsTemporal(
        this TableBuilder tableBuilder,
        Action<TemporalTableBuilder> buildAction)
    {
        ArgumentNullException.ThrowIfNull(tableBuilder);
        ArgumentNullException.ThrowIfNull(buildAction);
        buildAction(new TemporalTableBuilder(tableBuilder));
        return tableBuilder;
    }
}
