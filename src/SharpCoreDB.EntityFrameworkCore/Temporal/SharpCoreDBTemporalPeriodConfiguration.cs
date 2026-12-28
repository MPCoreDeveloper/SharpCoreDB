namespace SharpCoreDB.EntityFrameworkCore.Temporal;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// Writes the period annotations for the EF Core 11 temporal builders (issue #947) — the same
/// <see cref="SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation"/> values the <c>PropertyBuilder</c> chain of
/// issue #802 writes, plus the <see cref="SharpCoreDBTemporalPropertyExtensions.IsHiddenAnnotation"/> default of the
/// EF Core 11 shape (period columns are hidden unless <c>IsHidden(false)</c> is called).
/// </summary>
internal static class SharpCoreDBTemporalPeriodConfiguration
{
    /// <summary>
    /// Resolves the mapped property <paramref name="propertyName"/> of <paramref name="entityType"/> and marks it as
    /// the given period column of a temporal entity, returning the EF Core 11 period-property builder for the follow-up
    /// <c>IsHidden</c>/<c>HasColumnName</c>/<c>HasPrecision</c> calls.
    /// </summary>
    /// <param name="entityType">The entity type mapped to the temporal table.</param>
    /// <param name="propertyName">The name of the mapped CLR property.</param>
    /// <param name="period">The period marker: start or end.</param>
    /// <returns>The period-property builder.</returns>
    internal static TemporalPeriodPropertyBuilder Mark(
        IMutableEntityType entityType,
        string propertyName,
        string period)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);

        var property = entityType.FindProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"The temporal entity '{entityType.DisplayName()}' has no property '{propertyName}': " +
                "HasPeriodStart/HasPeriodEnd expect a mapped property of the entity type.");

        property.SetAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation, period);

        // Issue #947: the EF Core 11 shape hides the period columns by default; IsHidden(false) makes them visible.
        property.SetAnnotation(SharpCoreDBTemporalPropertyExtensions.IsHiddenAnnotation, true);
        return new TemporalPeriodPropertyBuilder(property);
    }
}
