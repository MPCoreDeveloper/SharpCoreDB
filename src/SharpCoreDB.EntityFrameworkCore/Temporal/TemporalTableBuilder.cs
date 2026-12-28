namespace Microsoft.EntityFrameworkCore.Metadata.Builders;

using SharpCoreDB.EntityFrameworkCore.Temporal;
using System.Linq.Expressions;

/// <summary>
/// Configures a temporal table of a SharpCoreDB entity (issue #947) — the EF Core 11 <c>TemporalTableBuilder</c> shape
/// reached through <c>ToTable("Employees", b =&gt; b.IsTemporal(t =&gt; …))</c>.
/// <para>
/// <c>HasPeriodStart</c>/<c>HasPeriodEnd</c> write the same annotations the <c>PropertyBuilder.HasPeriodStart()</c>
/// chain of issue #802 writes (<c>SharpCoreDB:TemporalPeriod</c> = <c>Start</c>/<c>End</c>); the model customizer
/// completes <c>SharpCoreDB:IsTemporal</c>, the DDL creates <c>&lt;table&gt;_History</c> and
/// <c>TemporalAll</c>/<c>TemporalAsOf</c> read it.
/// </para>
/// </summary>
public class TemporalTableBuilder
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TemporalTableBuilder"/> class.
    /// </summary>
    /// <param name="tableBuilder">The relational table builder of the entity's table.</param>
    public TemporalTableBuilder(TableBuilder tableBuilder)
    {
        ArgumentNullException.ThrowIfNull(tableBuilder);
        Builder = tableBuilder;
    }

    /// <summary>The relational table builder this temporal builder configures.</summary>
    public virtual TableBuilder Builder { get; }

    /// <summary>
    /// Maps <paramref name="propertyName"/> to the period start column of the temporal table (issue #947).
    /// </summary>
    /// <param name="propertyName">The name of the mapped CLR property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodStart(string propertyName) =>
        Mark(propertyName, SharpCoreDBTemporalPropertyExtensions.PeriodStart);

    /// <summary>
    /// Maps <paramref name="propertyName"/> to the period end column of the temporal table (issue #947).
    /// </summary>
    /// <param name="propertyName">The name of the mapped CLR property.</param>
    /// <returns>The period-property builder, for <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c>.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPeriodEnd(string propertyName) =>
        Mark(propertyName, SharpCoreDBTemporalPropertyExtensions.PeriodEnd);

    private TemporalPeriodPropertyBuilder Mark(string propertyName, string period) =>
        SharpCoreDBTemporalPeriodConfiguration.Mark(Builder.Metadata, propertyName, period);
}
