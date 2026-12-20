using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpCoreDB.EntityFrameworkCore.Query;

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Customizes the EF Core model for SharpCoreDB.
/// </summary>
public sealed class SharpCoreDBModelCustomizer(ModelCustomizerDependencies dependencies)
    : RelationalModelCustomizer(dependencies)
{
    /// <inheritdoc />
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);

        modelBuilder
            .HasDbFunction(typeof(SharpCoreDBDbFunctionsExtensions)
                .GetMethod(nameof(SharpCoreDBDbFunctionsExtensions.GraphTraverse)))
            .HasName("GRAPH_TRAVERSE");

        // Automatically treat integer/long primary keys as server-generated.
        // This is the standard pattern used by the SQLite, MySQL, and PostgreSQL providers
        // so that "HasKey + int property" produces a generated value on insert.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var pk = entityType.FindPrimaryKey();
            if (pk is null)
                continue;

            foreach (var property in pk.Properties)
            {
                if ((property.ClrType == typeof(int) || property.ClrType == typeof(long)) &&
                    property.ValueGenerated == ValueGenerated.Never)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .ValueGeneratedOnAdd();
                }
            }
        }

        // Harden DateTime support: convert DateTime <-> ISO-8601 string for storage.
        // This ensures reliable comparisons and avoids coercion/NRE issues in the provider.
        var dateTimeConverter = new ValueConverter<DateTime, string>(
            v => v.ToUniversalTime().ToString("o"),
            v => DateTime.Parse(v, null, System.Globalization.DateTimeStyles.RoundtripKind));

        var dateTimeOffsetConverter = new ValueConverter<DateTimeOffset, string>(
            v => v.UtcDateTime.ToString("o"),
            v => DateTimeOffset.Parse(v, null, System.Globalization.DateTimeStyles.RoundtripKind));

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) && property.GetValueConverter() is null)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .HasConversion(dateTimeConverter)
                        .HasColumnType("TEXT"); // Reliable TEXT (ISO-8601) storage like SQLite
                }
                else if (property.ClrType == typeof(DateTimeOffset) && property.GetValueConverter() is null)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .HasConversion(dateTimeOffsetConverter)
                        .HasColumnType("TEXT");
                }
            }
        }

        ApplyTemporalPeriods(modelBuilder);
    }

    /// <summary>
    /// Completes the period mapping declared with <c>HasPeriodStart()</c>/<c>HasPeriodEnd()</c> (issue #802): both
    /// columns are required as a pair, must be a date/time type outside the primary key, and are configured as
    /// database-generated and read-only — a value the user assigns is never sent in INSERT/UPDATE.
    /// </summary>
    private static void ApplyTemporalPeriods(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var (start, end) = FindPeriodProperties(entityType);
            if (start is null && end is null)
            {
                continue;
            }

            var (startProperty, endProperty) = RequirePeriodPair(entityType, start, end);
            entityType.SetAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation, true);
            ConfigurePeriodProperty(modelBuilder, entityType.ClrType, startProperty.Name);
            ConfigurePeriodProperty(modelBuilder, entityType.ClrType, endProperty.Name);
        }
    }

    private static (IMutableProperty? Start, IMutableProperty? End) FindPeriodProperties(IMutableEntityType entityType)
    {
        IMutableProperty? start = null;
        IMutableProperty? end = null;
        foreach (var property in entityType.GetProperties())
        {
            var period = property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value as string;
            if (period == SharpCoreDBTemporalPropertyExtensions.PeriodStart)
            {
                start = property;
            }
            else if (period == SharpCoreDBTemporalPropertyExtensions.PeriodEnd)
            {
                end = property;
            }
        }

        return (start, end);
    }

    private static (IMutableProperty Start, IMutableProperty End) RequirePeriodPair(
        IMutableEntityType entityType,
        IMutableProperty? start,
        IMutableProperty? end)
    {
        if (start is null || end is null)
        {
            throw new InvalidOperationException(
                $"The temporal entity '{entityType.DisplayName()}' must map both period columns: call " +
                "HasPeriodStart() on one property and HasPeriodEnd() on another.");
        }

        ValidatePeriodProperty(entityType, start);
        ValidatePeriodProperty(entityType, end);
        if (start == end)
        {
            throw new InvalidOperationException(
                $"The temporal entity '{entityType.DisplayName()}' maps the same property as start and end period.");
        }

        return (start, end);
    }

    private static void ConfigurePeriodProperty(ModelBuilder modelBuilder, Type clrType, string propertyName)
    {
        var propertyBuilder = modelBuilder.Entity(clrType).Property(propertyName);
        propertyBuilder.ValueGeneratedOnAddOrUpdate();
        propertyBuilder.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        propertyBuilder.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }

    private static void ValidatePeriodProperty(IReadOnlyEntityType entityType, IReadOnlyProperty property)
    {
        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (clrType != typeof(DateTime) && clrType != typeof(DateTimeOffset))
        {
            throw new InvalidOperationException(
                $"The period column '{entityType.DisplayName()}.{property.Name}' must be a DateTime or " +
                $"DateTimeOffset, not {property.ClrType.Name}.");
        }

        if (property.IsPrimaryKey())
        {
            throw new InvalidOperationException(
                $"The period column '{entityType.DisplayName()}.{property.Name}' cannot be part of the primary key.");
        }
    }
}
