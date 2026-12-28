namespace Microsoft.EntityFrameworkCore.Metadata.Builders;

using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>
/// Configures a temporal period property (issue #947) — the EF Core 11 <c>TemporalPeriodPropertyBuilder</c> shape: the
/// object returned by <c>HasPeriodStart(e =&gt; e.PeriodStart)</c> / <c>HasPeriodEnd(e =&gt; e.PeriodEnd)</c> on the
/// temporal table builder. Every member writes a property annotation and returns this builder, so the calls chain.
/// </summary>
public class TemporalPeriodPropertyBuilder
{
    private readonly IMutableProperty _property;

    /// <summary>
    /// Initializes a new instance of the <see cref="TemporalPeriodPropertyBuilder"/> class.
    /// </summary>
    /// <param name="propertyBuilder">The builder of the property mapped to the period column.</param>
    public TemporalPeriodPropertyBuilder(PropertyBuilder propertyBuilder)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        Builder = propertyBuilder;
        _property = propertyBuilder.Metadata;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TemporalPeriodPropertyBuilder"/> class over the mapped property.
    /// </summary>
    /// <param name="property">The metadata of the property mapped to the period column.</param>
    internal TemporalPeriodPropertyBuilder(IMutableProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        _property = property;
    }

    /// <summary>The builder of the property that maps the period column, when one was used to reach it.</summary>
    public virtual PropertyBuilder? Builder { get; }

    /// <summary>The metadata of the property that maps the period column.</summary>
    public virtual IMutableProperty Metadata => _property;

    /// <summary>
    /// Configures whether the period column is hidden from the entity <c>SELECT</c> (issue #947). A hidden period
    /// column is still filtered and ordered by in SQL (<c>Where(e =&gt; e.PeriodStart &gt; …)</c>,
    /// <c>OrderBy(e =&gt; e.PeriodEnd)</c>), but it is not read out of the table: the entity's period property keeps
    /// the default value. The temporal table builder hides the period columns by default, so <c>IsHidden(false)</c> is
    /// what makes them part of the entity <c>SELECT</c>.
    /// </summary>
    /// <param name="hidden">Whether the period column stays out of the entity <c>SELECT</c>.</param>
    /// <returns>The same builder, for chaining.</returns>
    public virtual TemporalPeriodPropertyBuilder IsHidden(bool hidden)
    {
        _property.SetAnnotation(SharpCoreDBTemporalPropertyExtensions.IsHiddenAnnotation, hidden);
        return this;
    }

    /// <summary>
    /// Configures the column name the period property maps to.
    /// </summary>
    /// <param name="name">The column name.</param>
    /// <returns>The same builder, for chaining.</returns>
    public virtual TemporalPeriodPropertyBuilder HasColumnName(string? name)
    {
        _property.SetColumnName(name);
        return this;
    }

    /// <summary>
    /// Configures the precision of the period column.
    /// </summary>
    /// <param name="precision">The precision.</param>
    /// <returns>The same builder, for chaining.</returns>
    public virtual TemporalPeriodPropertyBuilder HasPrecision(int precision)
    {
        _property.SetPrecision(precision);
        return this;
    }
}
