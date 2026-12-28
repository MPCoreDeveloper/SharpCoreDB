using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Temporal-table period mapping for the SharpCoreDB EF Core provider (issue #802): map regular CLR properties to the
/// row-validity period columns of a temporal entity — <c>HasPeriodStart()</c> / <c>HasPeriodEnd()</c> — instead of
/// reaching the columns through <c>EF.Property</c> magic strings.
/// <para>
/// The methods only annotate the model (<see cref="PeriodAnnotation"/> on the property and
/// <see cref="TemporalAnnotation"/> on the entity, completed by <c>SharpCoreDBModelCustomizer</c>); the DDL
/// generators create the history table and the query extensions read it (<c>TemporalAll</c> / <c>TemporalAsOf</c>).
/// </para>
/// </summary>
public static class SharpCoreDBTemporalPropertyExtensions
{
    /// <summary>The property annotation that marks a period column: <see cref="PeriodStart"/> or <see cref="PeriodEnd"/>.</summary>
    public const string PeriodAnnotation = "SharpCoreDB:TemporalPeriod";

    /// <summary>The entity annotation set (by the model customizer) on temporal entities.</summary>
    public const string TemporalAnnotation = "SharpCoreDB:IsTemporal";

    /// <summary>The period start column of a temporal entity.</summary>
    public const string PeriodStart = "Start";

    /// <summary>The period end column of a temporal entity.</summary>
    public const string PeriodEnd = "End";

    /// <summary>The suffix of the history table that holds the closed row versions of a temporal entity.</summary>
    public const string HistoryTableSuffix = "_History";

    /// <summary>
    /// The property annotation that marks a period column as hidden from the entity <c>SELECT</c> (issue #947). EF Core
    /// 11 spells this <c>TemporalPeriodPropertyBuilder.IsHidden</c>; a missing annotation (the <c>PropertyBuilder</c>
    /// chain of issue #802) means the period column stays visible, and the EF Core 11 temporal builder writes
    /// <see langword="true"/> unless <c>IsHidden(false)</c> is called.
    /// </summary>
    public const string IsHiddenAnnotation = "SharpCoreDB:IsHidden";

    /// <summary>
    /// Whether the period column of <paramref name="property"/> is hidden from the entity <c>SELECT</c> (issue #947): a
    /// hidden period column is filtered and ordered by in SQL but never read out of the table, so the entity's CLR
    /// property keeps the default value.
    /// </summary>
    /// <param name="property">The mapped property.</param>
    /// <returns><see langword="true"/> when the column is hidden.</returns>
    public static bool IsHidden(IReadOnlyProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return property.FindAnnotation(IsHiddenAnnotation)?.Value is true;
    }

    /// <summary>
    /// Maps the property to the period start column of a temporal entity.
    /// </summary>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder HasPeriodStart(this PropertyBuilder builder) => MarkPeriod(builder, PeriodStart);

    /// <summary>Strongly typed overload of <see cref="HasPeriodStart(PropertyBuilder)"/>.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder<TProperty> HasPeriodStart<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        MarkPeriod(builder, PeriodStart);
        return builder;
    }

    /// <summary>
    /// Maps the property to the period end column of a temporal entity.
    /// </summary>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder HasPeriodEnd(this PropertyBuilder builder) => MarkPeriod(builder, PeriodEnd);

    /// <summary>Strongly typed overload of <see cref="HasPeriodEnd(PropertyBuilder)"/>.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder<TProperty> HasPeriodEnd<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        MarkPeriod(builder, PeriodEnd);
        return builder;
    }

    private static PropertyBuilder MarkPeriod(PropertyBuilder builder, string period)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(PeriodAnnotation, period);
        return builder;
    }
}
